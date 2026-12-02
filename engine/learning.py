"""Self-learning, phase 1: the student works checkable tasks, outside graders grade them, everything is recorded.

Stores live in one learning folder: settings.json, ledger.db (the task ledger), log/YYYY-MM-DD.jsonl (the work log),
problem-sets/ (raw downloads and manifest.json) and exam/<family>/{visible,hidden}.jsonl (never queued as tasks).
The model call and the sandbox runner are passed in as plain callables, so nothing here needs a GPU, network or sandbox.
Standard library only.
"""
from __future__ import annotations

import functools
import hashlib
import json
import os
import random
import re
import secrets
import sqlite3
import time
import urllib.error
import urllib.request
from pathlib import Path
from typing import Callable, Iterator

DEFAULTS = {
    "hours": 24,
    "retry_cap": 3,
    "retry_delay_hours": 24,
    "recheck_days": [1, 7, 30],
    "meaning_threshold": 0.9,
    "exam_fraction": 0.3,
    "exam_seed": 0,
    "code_timeout_seconds": 10,
    "max_reply_tokens": 1024,
    "student_profile": "profiles/student-gemma-4-e2b.json",
    "student_sampling": {"temperature": 0},
    "fetch_timeout_seconds": 120,
    "output_tail_chars": 2000,
    "idle_poll_seconds": 60,
    "incident_pause_seconds": 60,
    "incident_cap": 3,
    "student_timeout_seconds": 600,
    # phase 2: memory and knowledge
    "memory_block_chars": 1500,
    "memory_lookup": 5,
    "memory_extract": True,
    "memory_dup_jaccard": 0.8,
    "claim_max_chars": 1000,
    "feed_max_items": 50,
    "knowledge_lookup": 5,
    "knowledge_block_chars": 2000,
    "claims_page": 50,
    "starter_feeds": ["https://feeds.bbci.co.uk/news/world/rss.xml", "https://news.ycombinator.com/rss"],
    "page_max_chars": 4000,
    "tool_lookup": 10,
    "search_max_terms": 32,
    # phase 3: sleep. max_hours per --learn run, split into work_hours and the rest for sleep (time_split)
    "max_hours": 24,
    "work_hours": 20,
    "sleep_min_examples": 200,
    "train_min_examples": 50,
    "train_cap": 2000,
    "replay_fraction": 0.3,
    "anchor_fraction": 0.1,
    "heldout_fraction": 0.1,
    "exam_hidden_sample": 200,
    "exam_visible_sample": 100,
    "general_sample": 300,
    # the general-ability set: "mmlu_pro" (general/mmlu_pro.jsonl, from import_general) or anything else for the BBH
    # fallback, which is also used while that file is missing: these BBH tasks, never trained on
    "general_source": "mmlu_pro",
    "general_bbh_tasks": ["date_understanding", "navigate", "snarks"],
    "gate_min_gain": 1,
    "gate_family_drop": 2,
    "gate_general_drop": 1,
    "gate_gap_widen": 3,
    "gate_p": 0.05,  # added on top of the spec's gate (phase 0's noise floor); null turns the sign test off
    "keep_builds": 5,
    "claim_expiry_days": 90,
    "trainer_python": "",
    "trainer_llama_cpp": "",
    "trainer_max_idle_gb": 2.0,
    "trainer_idle_wait_seconds": 60,
    "trainer_timeout_minutes": 60,
    "forget_tolerance": 2,  # --learn-test: family A may drop at most this many points from night A to night C (spec)
}
DAY_SECONDS = 86400.0


def time_split(settings: dict) -> tuple[float, float, float]:
    """(max, work, sleep) hours of one --learn run: max_hours clamped to [1, 168] (a non-number is the default), work_hours
    to [0, max]; sleep is always the rest (Jordan's time setting; the spec's 20/4 is the default)."""
    def number(key: str) -> float:
        value = settings.get(key, DEFAULTS[key])
        return float(value) if isinstance(value, (int, float)) and not isinstance(value, bool) else float(DEFAULTS[key])
    max_h = min(max(number("max_hours"), 1.0), 168.0)
    work = min(max(number("work_hours"), 0.0), max_h)
    return max_h, work, max_h - work


def load_settings(folder: Path) -> dict:
    """DEFAULTS overlaid with <folder>/settings.json, which is written with DEFAULTS when missing."""
    path = Path(folder) / "settings.json"
    if not path.exists():
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(json.dumps(DEFAULTS, indent=2), encoding="utf-8")
    return {**DEFAULTS, **json.loads(path.read_text(encoding="utf-8"))}


def next_schedule(attempts: int, passes: int, verdict: str, now: float, settings: dict) -> tuple[str, float | None,
                                                                                                 str | None]:
    """(state, next_due, due_reason) after a verdict; attempts and passes already count it. The one scheduling rule,
    used by Ledger.record and replayed by audit."""
    if verdict == "pass":
        days = settings["recheck_days"]
        if passes <= len(days):
            gap = days[passes - 1] - (days[passes - 2] if passes >= 2 else 0)
            return "passed", now + gap * DAY_SECONDS, "recheck"
        return "passed", None, None
    if attempts - passes >= settings["retry_cap"]:
        return "parked", None, None
    return "failed", now + settings["retry_delay_hours"] * 3600.0, "retry"


# ---- the task ledger

class Ledger:
    """One row per task fingerprint. States: queued | passed | failed | parked."""

    COLUMNS = ("fingerprint", "kind", "family", "subject", "input_version", "source", "payload", "check_json", "state",
               "attempts", "passes", "last_verdict", "next_due", "due_reason", "created", "updated")

    def __init__(self, path: Path):
        Path(path).parent.mkdir(parents=True, exist_ok=True)
        self.db = sqlite3.connect(str(path))
        self.db.execute("""CREATE TABLE IF NOT EXISTS tasks (fingerprint TEXT PRIMARY KEY, kind TEXT, family TEXT,
            subject TEXT, input_version TEXT, source TEXT, payload JSON, check_json JSON, state TEXT,
            attempts INTEGER, passes INTEGER, last_verdict TEXT, next_due REAL NULL, due_reason TEXT, created REAL,
            updated REAL)""")
        self.db.commit()

    def close(self) -> None:
        self.db.close()

    def _task(self, row: tuple) -> dict:
        task = dict(zip(self.COLUMNS, row))
        task["payload"] = json.loads(task["payload"])
        task["check"] = json.loads(task.pop("check_json"))
        return task

    def _select(self, where: str = "1", args: tuple = ()) -> list[dict]:
        cols = ", ".join(self.COLUMNS)
        return [self._task(r) for r in self.db.execute(f"SELECT {cols} FROM tasks WHERE {where}", args)]

    def add(self, task: dict) -> bool:
        """Queue a task; False when its fingerprint is already in the ledger."""
        now = time.time()
        with self.db:
            cur = self.db.execute(
                "INSERT OR IGNORE INTO tasks VALUES (?, ?, ?, ?, ?, ?, ?, ?, 'queued', 0, 0, NULL, NULL, NULL, ?, ?)",
                (task["fingerprint"], task["kind"], task["family"], task["subject"], task["input_version"],
                 task["source"], json.dumps(task["payload"]), json.dumps(task["check"]), now, now))
        return cur.rowcount == 1

    def get(self, fp: str) -> dict | None:
        found = self._select("fingerprint = ?", (fp,))
        return found[0] if found else None

    def record(self, fp: str, verdict: str, now: float, settings: dict) -> None:
        """Apply a verdict. Pass k schedules the next recheck after the gap between recheck_days offsets k-1 and k, so
        on-time rechecks land 1, 7 and 30 days after the first pass. Fail: retry after retry_delay_hours; parked once
        the task has failed retry_cap times in all."""
        task = self.get(fp)
        if task is None:
            raise KeyError(fp)
        attempts, passes = task["attempts"] + 1, task["passes"] + (verdict == "pass")
        state, next_due, reason = next_schedule(attempts, passes, verdict, now, settings)
        with self.db:
            self.db.execute("""UPDATE tasks SET state = ?, attempts = ?, passes = ?, last_verdict = ?, next_due = ?,
                due_reason = ?, updated = ? WHERE fingerprint = ?""",
                            (state, attempts, passes, verdict, next_due, reason, now, fp))

    def due(self, now: float) -> list[dict]:
        """Scheduled repeats (rechecks and retries) whose time has come, oldest due first."""
        return self._select("next_due IS NOT NULL AND next_due <= ? ORDER BY next_due, rowid", (now,))

    def queued(self) -> Iterator[dict]:
        return iter(self._select("state = 'queued' ORDER BY rowid"))

    def all(self) -> list[dict]:
        return self._select("1 ORDER BY rowid")


# ---- the work log

class WorkLog:
    """Append-only JSON lines, one file per UTC day (by the row's "time", else now), flushed and fsynced per line."""

    def __init__(self, folder: Path):
        self.dir = Path(folder) / "log"

    def append(self, row: dict) -> None:
        self.dir.mkdir(parents=True, exist_ok=True)
        day = time.strftime("%Y-%m-%d", time.gmtime(row.get("time", time.time())))
        path = self.dir / f"{day}.jsonl"
        with open(path, "a+b") as f:
            f.seek(0, os.SEEK_END)
            if f.tell():
                f.seek(-1, os.SEEK_END)
                cut = f.read(1) != b"\n"  # a kill mid-write left a fragment: keep it on its own line
            else:
                cut = False
            f.write((("\n" if cut else "") + json.dumps(row) + "\n").encode("utf-8"))
            f.flush()
            os.fsync(f.fileno())

    def rows(self, bad: list | None = None) -> Iterator[dict]:
        """Every row in order. A line that is not JSON (a fragment left by a kill mid-write) raises, or, when `bad` is
        given, is appended to it and skipped."""
        for path in sorted(self.dir.glob("*.jsonl")):
            with open(path, encoding="utf-8") as f:
                for line in f:
                    if line.strip():
                        try:
                            yield json.loads(line)
                        except ValueError:
                            if bad is None:
                                raise
                            bad.append(line.rstrip("\r\n"))


# ---- problem sets and the exam split

BBH_TASKS = ("boolean_expressions causal_judgement date_understanding disambiguation_qa dyck_languages formal_fallacies "
             "geometric_shapes hyperbaton logical_deduction_five_objects logical_deduction_seven_objects "
             "logical_deduction_three_objects movie_recommendation multistep_arithmetic_two navigate object_counting "
             "penguins_in_a_table reasoning_about_colored_objects ruin_names salient_translation_error_detection snarks "
             "sports_understanding temporal_sequences tracking_shuffled_objects_five_objects "
             "tracking_shuffled_objects_seven_objects tracking_shuffled_objects_three_objects web_of_lies "
             "word_sorting").split()
_GSM8K = "https://raw.githubusercontent.com/openai/grade-school-math/master/grade_school_math/data/"
SOURCES = [
    {"family": "gsm8k", "licence": "MIT", "parser": "gsm8k", "urls": [_GSM8K + "train.jsonl", _GSM8K + "test.jsonl"]},
    {"family": "bbh", "licence": "MIT", "parser": "bbh",
     "urls": [f"https://raw.githubusercontent.com/suzgunmirac/BIG-Bench-Hard/main/bbh/{t}.json" for t in BBH_TASKS]},
    {"family": "mbpp", "licence": "CC BY 4.0", "parser": "mbpp",
     "urls": ["https://raw.githubusercontent.com/google-research/google-research/master/mbpp/mbpp.jsonl"]},
]
MBPP_EXAM_IDS = range(11, 511)  # MBPP's official test split
# MMLU-Pro's test split (MIT) as JSON pages: its parquet file needs more than the standard library
MMLU_PRO_ROWS = ("https://datasets-server.huggingface.co/rows?dataset=TIGER-Lab%2FMMLU-Pro&config=default&split=test"
                 "&offset={offset}&length=100")


def urlopen_bytes(url: str, timeout: float | None = None) -> bytes:
    with urllib.request.urlopen(url, timeout=timeout) as r:
        return r.read()


def _norm_text(text: str) -> str:
    return " ".join(text.lower().split())


def fingerprint(kind: str, subject: str, text: str, check: dict) -> tuple[str, str]:
    """(fingerprint, input_version): input_version hashes the normalised text plus the check."""
    version = hashlib.sha256((_norm_text(text) + "\n" + json.dumps(check, sort_keys=True)).encode()).hexdigest()
    return hashlib.sha256(f"{kind}|{subject}|{version}".encode()).hexdigest(), version


def student_prompt(text: str, check: dict) -> str:
    """Decision 6: known-answer prompts ask for a closing answer line; test prompts show the asserts (MBPP style)."""
    if check["type"] == "answer":
        return f"{text}\n\nFinish with: The answer is <answer>."
    return (f"You are an expert Python programmer, and here is your task: {text} Your code should pass these tests:\n\n"
            f"{check['code']}\n\nReply with one Python code block.")


def _lines(data: bytes) -> list[dict]:
    return [json.loads(l) for l in data.decode("utf-8").splitlines() if l.strip()]


def _parse_gsm8k(files: dict, settings: dict) -> Iterator[tuple[dict, bool]]:
    for url, data in files.items():
        split = url.rsplit("/", 1)[1].split(".")[0]
        for i, row in enumerate(_lines(data)):
            answer = row["answer"].rsplit("####", 1)[1].strip().replace(",", "")
            yield {"subject": f"{split}/{i}", "text": row["question"],
                   "check": {"type": "answer", "answer": answer}}, split == "test"


def _parse_bbh(files: dict, settings: dict) -> Iterator[tuple[dict, bool]]:
    for url, data in files.items():
        task = url.rsplit("/", 1)[1][:-len(".json")]
        examples = json.loads(data)["examples"]
        rng = random.Random(f"{settings['exam_seed']}:{task}")
        held = set(rng.sample(range(len(examples)), round(len(examples) * settings["exam_fraction"])))
        for i, ex in enumerate(examples):
            yield {"subject": f"{task}/{i}", "text": ex["input"],
                   "check": {"type": "answer", "answer": str(ex["target"])}}, i in held


def _parse_mbpp(files: dict, settings: dict) -> Iterator[tuple[dict, bool]]:
    for data in files.values():
        for row in _lines(data):
            check = {"type": "tests", "code": "\n".join(row["test_list"]), "setup": row.get("test_setup_code") or ""}
            yield {"subject": str(row["task_id"]), "text": row["text"], "check": check}, row["task_id"] in MBPP_EXAM_IDS


PARSERS = {"gsm8k": _parse_gsm8k, "bbh": _parse_bbh, "mbpp": _parse_mbpp}


def _write_jsonl(path: Path, rows: list[dict]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(".tmp")
    tmp.write_text("".join(json.dumps(r) + "\n" for r in rows), encoding="utf-8")
    os.replace(tmp, path)


def _read_jsonl(path: Path) -> list[dict]:
    return _lines(path.read_bytes()) if path.exists() else []


def import_sets(folder: Path, fetch: Callable[[str], bytes] = urlopen_bytes, now: float | None = None) -> dict:
    """Fetch every source, record it in problem-sets/manifest.json, split off each family's exam (only when the family
    has none yet; once written, the exam files decide what is exam) and queue every other item as a task."""
    folder, now = Path(folder), time.time() if now is None else now
    settings = load_settings(folder)
    get = functools.partial(urlopen_bytes, timeout=settings["fetch_timeout_seconds"]) if fetch is urlopen_bytes else fetch
    sets = folder / "problem-sets"
    manifest_path = sets / "manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8")) if manifest_path.exists() else {}
    ledger, result = Ledger(folder / "ledger.db"), {}
    try:
        for source in SOURCES:
            family, files = source["family"], {}
            for url in source["urls"]:
                data = get(url)
                rel = f"{family}/{url.rsplit('/', 1)[1]}"
                (sets / family).mkdir(parents=True, exist_ok=True)
                (sets / rel).write_bytes(data)
                manifest[url] = {"family": family, "licence": source["licence"], "file": rel,
                                 "sha256": hashlib.sha256(data).hexdigest(),
                                 "fetched": time.strftime("%Y-%m-%d", time.gmtime(now))}
                files[url] = data
            items = list(PARSERS[source["parser"]](files, settings))
            exam_dir = folder / "exam" / family
            visible, hidden = exam_dir / "visible.jsonl", exam_dir / "hidden.jsonl"
            if not visible.exists():
                exam = [dict(item, family=family, prompt=student_prompt(item["text"], item["check"]))
                        for item, is_exam in items if is_exam]
                random.Random(settings["exam_seed"]).shuffle(exam)
                _write_jsonl(hidden, exam[len(exam) // 2:])
                _write_jsonl(visible, exam[:len(exam) // 2])  # written last: its presence marks a complete exam
            exam = _read_jsonl(visible) + _read_jsonl(hidden)
            exam_keys = {r["subject"] for r in exam} | {_norm_text(r["text"]) for r in exam}
            # Exam items, and copies of their text elsewhere in the set, are never queued.
            pool = [item for item, is_exam in items
                    if not is_exam and not {item["subject"], _norm_text(item["text"])} & exam_keys]
            added = duplicates = 0
            seen = set()
            for item in pool:
                text = _norm_text(item["text"])
                fp, version = fingerprint(family, item["subject"], item["text"], item["check"])
                known = ledger.get(fp) is not None
                if not known and text in seen:
                    duplicates += 1
                    continue
                seen.add(text)
                added += not known and ledger.add(
                    {"fingerprint": fp, "kind": family, "family": family, "subject": item["subject"],
                     "input_version": version, "source": family, "check": item["check"],
                     "payload": {"prompt": student_prompt(item["text"], item["check"]), "text": item["text"]}})
            result[family] = {"tasks": added, "exam_visible": len(_read_jsonl(visible)),
                              "exam_hidden": len(_read_jsonl(hidden)), "duplicates": duplicates}
        sets.mkdir(parents=True, exist_ok=True)
        manifest_path.write_text(json.dumps(manifest, indent=1), encoding="utf-8")
    finally:
        ledger.close()
    result["general"] = import_general(folder, fetch, now)
    return result


def import_general(folder: Path, fetch: Callable[[str], bytes] = urlopen_bytes, now: float | None = None) -> dict:
    """Fetch MMLU-Pro's test split once into general/mmlu_pro.jsonl (rows: subject, text with lettered options, check,
    category) and record it in problem-sets/manifest.json. The general-ability set only: never queued, never trained
    on, so nothing here touches the ledger. Does nothing when the file exists."""
    folder, now = Path(folder), time.time() if now is None else now
    path = folder / "general" / "mmlu_pro.jsonl"
    if path.exists():
        return {"rows": len(_read_jsonl(path)), "fetched": False}
    pause = 0.0
    if fetch is urlopen_bytes:
        fetch, pause = functools.partial(urlopen_bytes, timeout=load_settings(folder)["fetch_timeout_seconds"]), 2.0
    rows, total = [], None
    while total is None or len(rows) < total:
        if rows:
            time.sleep(pause)  # polite to the shared API
        # it rate-limits (a 429 with no Retry-After): wait and retry, about 8 minutes in all before giving up
        for wait in (10, 30, 60, 120, 240, None):
            try:
                page = json.loads(fetch(MMLU_PRO_ROWS.format(offset=len(rows))))
                break
            except urllib.error.HTTPError as e:
                if wait is None or (e.code != 429 and e.code < 500):
                    raise
                time.sleep(wait)
        total = page["num_rows_total"]
        if not page["rows"]:
            raise ValueError(f"MMLU-Pro: an empty page at offset {len(rows)} of {total}")
        for r in (r["row"] for r in page["rows"]):
            options = "".join(f"\n({chr(ord('A') + i)}) {o}" for i, o in enumerate(r["options"]))
            rows.append({"subject": f"mmlu_pro/{r['question_id']}", "text": f"{r['question']}\nOptions:{options}",
                         "check": {"type": "answer", "answer": r["answer"]}, "category": r["category"]})
    _write_jsonl(path, rows)
    manifest_path = folder / "problem-sets" / "manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8")) if manifest_path.exists() else {}
    manifest[MMLU_PRO_ROWS] = {"family": "general", "licence": "MIT", "file": "../general/mmlu_pro.jsonl",
                               "sha256": hashlib.sha256(path.read_bytes()).hexdigest(),
                               "fetched": time.strftime("%Y-%m-%d", time.gmtime(now)), "rows": len(rows)}
    manifest_path.parent.mkdir(parents=True, exist_ok=True)
    manifest_path.write_text(json.dumps(manifest, indent=1), encoding="utf-8")
    return {"rows": len(rows), "fetched": True}


# ---- the backlog and the picker

def _words(text: str) -> set[str]:
    return set(re.findall(r"\w+", text.lower()))


def search_terms(query: str, settings: dict) -> list[str]:
    """A search's words: the query's distinct words (case-insensitive) of 3 or more characters, the first
    search_max_terms of them."""
    words = dict.fromkeys(w.lower() for w in re.findall(r"\w+", query or "") if len(w) >= 3)
    return list(words)[:settings["search_max_terms"]]


def _jaccard(a: set, b: set) -> float:
    return len(a & b) / len(a | b) if a | b else 1.0


def _backlog_check(item) -> tuple[dict | None, str]:
    """(normalised check, "") for a usable backlog item, else (None, reason)."""
    if not isinstance(item, dict):
        return None, "not a JSON object"
    for key in ("id", "kind", "prompt"):
        if item.get(key) in (None, ""):
            return None, f"missing {key}"
    if not isinstance(item["kind"], str) or not isinstance(item["prompt"], str) or not item["prompt"].strip():
        return None, "kind and prompt must be text"
    check = item.get("check")
    if not isinstance(check, dict):
        return None, "no check"
    answer, code, setup = check.get("answer"), check.get("code"), check.get("setup") or ""
    if check.get("type") == "answer" and isinstance(answer, (str, int, float)) and str(answer).strip():
        return {"type": "answer", "answer": str(answer)}, ""
    if check.get("type") == "tests" and isinstance(code, str) and code.strip() and isinstance(setup, str):
        return {"type": "tests", "code": code, "setup": setup}, ""
    return None, 'check must be {"type": "answer", "answer"} or {"type": "tests", "code"}'


def _append_lines(path: Path, lines: list[str]) -> None:
    if lines:
        with open(path, "a", encoding="utf-8") as f:
            f.write("".join(l + "\n" for l in lines))


def intake_backlog(folder: Path, ledger: Ledger, settings: dict) -> int:
    """Move backlog.jsonl lines into the ledger (source backlog). Lines that are malformed, lack a check, or reword a
    task of the same kind (Jaccard >= meaning_threshold) go to backlog-rejected.jsonl with a reason; added lines go to
    backlog-taken.jsonl. Lines appended to backlog.jsonl meanwhile stay there. Returns the number added."""
    path = Path(folder) / "backlog.jsonl"
    raw = path.read_bytes() if path.exists() else b""
    if not raw.strip():
        return 0
    taken, rejected, added = [], [], 0
    exam = {_norm_text(r["text"]) for name in ("visible", "hidden")
            for p in (Path(folder) / "exam").glob(f"*/{name}.jsonl") for r in _read_jsonl(p) if "text" in r}

    def reject(line: str, reason: str) -> None:
        rejected.append(json.dumps({"time": time.time(), "reason": reason, "line": line}))

    for line in raw.decode("utf-8", errors="replace").splitlines():
        if not line.strip():
            continue
        try:
            item = json.loads(line)
        except ValueError:
            reject(line, "not JSON")
            continue
        check, reason = _backlog_check(item)
        if check is None:
            reject(line, reason)
            continue
        kind, text = f"backlog:{item['kind']}", item["prompt"]
        fp, version = fingerprint(kind, str(item["id"]), text, check)
        if ledger.get(fp) is None:  # else it was added before a crash: just finish moving the line
            if _norm_text(text) in exam:
                reject(line, "matches an exam question")
                continue
            words = _words(text)
            copy = next((t for t in ledger._select("kind = ?", (kind,))
                         if _jaccard(words, _words(t["payload"].get("text", t["payload"]["prompt"])))
                         >= settings["meaning_threshold"]), None)
            if copy:
                reject(line, f"reworded copy of {copy['fingerprint']} (subject {copy['subject']})")
                continue
            added += ledger.add({"fingerprint": fp, "kind": kind, "family": "backlog", "subject": str(item["id"]),
                                 "input_version": version, "source": "backlog", "check": check,
                                 "payload": {"prompt": student_prompt(text, check), "text": text}})
        taken.append(line)
    _append_lines(path.with_name("backlog-taken.jsonl"), taken)
    _append_lines(path.with_name("backlog-rejected.jsonl"), rejected)
    current = path.read_bytes()
    tmp = path.with_suffix(".tmp")
    tmp.write_bytes(current[len(raw):] if current.startswith(raw) else current)
    os.replace(tmp, path)
    return added


def pick(ledger: Ledger, now: float, skip: set[str] = frozenset(), families: set[str] | None = None) -> dict | None:
    """Due scheduled repeats (oldest due first), then queued backlog tasks, then queued problem-set tasks from the
    least-worked family (ties by name), which rotates the families. Fingerprints in `skip` are passed over; with
    `families`, only tasks of those families (backlog tasks are family "backlog"). None when idle."""
    due = [t for t in ledger.due(now) if t["fingerprint"] not in skip and (families is None or t["family"] in families)]
    if due:
        return due[0]
    ok = f" AND fingerprint NOT IN ({','.join('?' * len(skip))})" if skip else ""
    found = ledger._select(f"state = 'queued' AND source = 'backlog'{ok} ORDER BY rowid LIMIT 1", tuple(skip))
    if found and (families is None or "backlog" in families):
        return found[0]
    for (family,) in ledger.db.execute("""SELECT family FROM tasks WHERE source != 'backlog' GROUP BY family
            HAVING SUM(state = 'queued') > 0 ORDER BY SUM(state != 'queued'), family""").fetchall():
        if families is not None and family not in families:
            continue
        found = ledger._select(f"state = 'queued' AND source != 'backlog' AND family = ?{ok} ORDER BY rowid LIMIT 1",
                               (family, *skip))
        if found:
            return found[0]
    return None


# ---- graders

NUMBER = r"-?\$?\d[\d,]*(?:\.\d+)?"
OPTION = r"\([A-Za-z]\)"
_END_PUNCT = " \t\r\n.,;:!?\"'`*_"


def normalise(answer: str) -> str:
    """Phase 0's number rules (commas, $, trailing zeros); an option letter becomes "(x)"; anything else is lowercased
    with whitespace collapsed. Punctuation is stripped at the ends (brackets are kept: they are dyck answers)."""
    s = answer.strip(_END_PUNCT)
    if re.fullmatch(NUMBER, s):
        n = s.replace(",", "").replace("$", "")
        return n.rstrip("0").rstrip(".") if "." in n else n
    if re.fullmatch(r"\(?[A-Za-z]\)?", s):
        return f"({s.strip('()').lower()})"
    return " ".join(s.split()).lower()


def extract_answer(text: str) -> str | None:
    """What follows the last "The answer is" or "Answer:" (to the end of its clause; a leading number or option letter
    wins), else a reply that is only an option letter ("C", "**C**"), else the reply's last number or option letter."""
    text = re.sub(r"\$?\\boxed\{([^{}]*)\}\$?", r"\1", text)
    if re.fullmatch(r"\(?[A-Za-z]\)?", text.strip(_END_PUNCT)):
        return normalise(text)
    marked = re.findall(r"answer(?:\s+is\s*:?|\s*:)\s*([^\n]*)", text, re.I)
    if marked:
        said = re.split(r"[.,;]\s", marked[-1])[0].strip(_END_PUNCT)
        lead = re.match(rf"({OPTION})(?!\w)", said)
        numbers = re.findall(NUMBER, said)
        answer = normalise(lead.group(1) if lead else numbers[-1] if numbers else said)
        if answer:
            return answer
    found = re.findall(rf"{OPTION}|{NUMBER}", text)
    return normalise(found[-1]) if found else None


def extract_code(text: str) -> str | None:
    """The last closed fenced code block (```python, ```py or plain ```)."""
    blocks = re.findall(r"```[ \t]*(?:python3?|py)?[ \t]*\r?\n(.*?)```", text, re.S | re.I)
    return blocks[-1] if blocks else None


def grade(task: dict, reply: str, run_check: Callable[[str, float], tuple[int | None, str]], settings: dict) -> dict:
    """Known answer (rank 3): the extracted answer equals the check's. Tests (rank 1): setup + the reply's code + the
    asserts, run by run_check(program, timeout); exit 0 with the closing marker in the output passes, None means it timed out."""
    check = task["check"]
    if check["type"] == "answer":
        grader = {"rank": 3, "name": "known_answer"}
        got, want = extract_answer(reply), normalise(check["answer"])
        if got is None:
            return {"verdict": "fail", "grader": grader, "detail": f"no answer found in the reply (expected {want!r})"}
        return {"verdict": "pass" if got == want else "fail", "grader": grader,
                "detail": f"expected {want!r}, got {got!r}"}
    if check["type"] == "tests":
        grader = {"rank": 1, "name": "tests"}
        code = extract_code(reply)
        if code is None:
            return {"verdict": "fail", "grader": grader, "detail": "no code block in the reply"}
        marker = secrets.token_hex(8)  # printed after the asserts: exit 0 alone could be the student's own sys.exit(0)
        program = "\n\n".join(part for part in (check.get("setup", ""), code, check["code"], f'print("{marker}")') if part)
        timeout = settings["code_timeout_seconds"]
        exit_code, output = run_check(program, timeout)
        finished = marker in output
        tail = output.replace(marker + "\n", "").replace(marker, "")[-settings["output_tail_chars"]:]
        if exit_code is None:
            return {"verdict": "fail", "grader": grader, "detail": f"timed out after {timeout} s\n{tail}"}
        note = " but the asserts never finished (the code exited early)" if exit_code == 0 and not finished else ""
        return {"verdict": "pass" if exit_code == 0 and finished else "fail", "grader": grader,
                "detail": f"exit {exit_code}{note}\n{tail}"}
    raise ValueError(f"unknown check type {check['type']!r}")


def parse_run_result(text: str) -> tuple[int | None, str]:
    """The engine's run_command result as (exit code, output); None when it timed out. Any other head (the sandbox is
    not set up, a refusal) raises: the sandbox failed, not the student."""
    head, _, output = text.partition("\n")
    found = re.match(r"EXIT (-?\d+)", head)
    if found:
        return int(found.group(1)), output
    if head.startswith("TIMED OUT"):
        return None, output
    raise RuntimeError(f"the sandbox did not run the check: {text[:500]}")


# ---- the student and the day loop

LEARN_SYSTEM = "You are a careful student. Work the task step by step, then give the result in the form it asks for."
STUDENT_PROFILE = {"name": "Gemma 4 E2B", "weights_id": "unsloth/gemma-4-E2B-it",
                   "gguf": "W:\\.llm_models\\gemma-4-E2B-it-Q8_0.gguf", "adapter": None, "chat_template": "gemma-4",
                   "context": 8192, "recipe": {"method": "LoRA", "precision": "16-bit", "r": 8, "alpha": 8,
                                               "learning_rate": 2e-4, "epochs": 2, "trainer": "unsloth"},
                   "train_memory_gb": 12, "trains_on": "this PC", "weights_path": "W:\\.llm_models\\gemma-4-E2B-it"}
BUILD_HEAD_BYTES = 16 * 1024 * 1024  # Decision 5's build id hashes this much of the GGUF; part of the id, not a tunable


def load_profile(folder: Path, settings: dict) -> dict:
    """The student profile; written with STUDENT_PROFILE when missing, never overwritten."""
    path = Path(folder) / settings["student_profile"]
    if not path.exists():
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(json.dumps(STUDENT_PROFILE, indent=2), encoding="utf-8")
    return json.loads(path.read_text(encoding="utf-8"))


def student_role(profile: dict, settings: dict, live_adapter: str | None = None) -> dict:
    """The engine's config role for the student: its GGUF served by the app's llama-server, thinking off per call. The
    live build's adapter (live_adapter, else the profile's) is served with --lora; being in the args, its path is part of
    the server signature. Only a READY build's adapter.gguf is ever loaded."""
    adapter = live_adapter or profile.get("adapter")
    args = ["--flash-attn", "on"]
    if adapter:
        path = Path(adapter)
        if path.name != "adapter.gguf" or not path.is_file() or not (path.parent / "READY").is_file():
            raise ValueError(f"not a READY build's adapter.gguf: {adapter}")
        args += ["--lora", str(adapter)]
    gguf = profile["gguf"]
    return {"auto_load": {"model_path": gguf, "gguf_file": gguf, "max_seq_length": profile["context"], "gpu_layers": -1,
                          "gpu_memory_mode": "manual", "n_parallel": 1, "llama_extra_args": args},
            "sampling": {"max_tokens": settings["max_reply_tokens"], **settings["student_sampling"]},
            "timeout_seconds": settings["student_timeout_seconds"]}


def build_id(profile: dict, adapter: str | None = None) -> dict:
    """Decision 5: the student build every work-log row records; build_id is the adapter's build folder (None: base)."""
    with open(profile["gguf"], "rb") as f:
        head = hashlib.sha256(f.read(BUILD_HEAD_BYTES)).hexdigest()
    adapter = adapter or profile.get("adapter")
    path = Path(adapter.replace("\\", "/")) if adapter else None
    return {"gguf": Path(profile["gguf"]).name, "gguf_sha256_head": head,
            "adapter": path.name if path else None, "build_id": path.parent.name if path else None}


def run_day(folder: Path, ask: Callable[[dict], str], run_check: Callable[[str, float, str], tuple[int | None, str]],
            settings: dict, clock: Callable[[], float] = time.time, should_stop: Callable[[], bool] = lambda: False,
            build: dict | None = None, sleep: Callable[[float], None] = time.sleep,
            emit: Callable[..., None] = lambda event, **data: None, families: set[str] | None = None) -> dict:
    """Work tasks (only of `families` when given) until <folder>/STOP exists, `hours` have passed or should_stop(). Each task: ask the student, grade
    the reply (run_check(program, timeout, fingerprint) runs a tests check), append the work-log row, then record the
    verdict in the ledger, so a kill between the two re-runs the task once with the same attempt number. An exception
    while asking or checking (or in intake, picking or recording) is written to incidents.jsonl and the task stays
    unrecorded, so it is picked again, up to `incident_cap` incidents per task; then it is set aside for this run."""
    folder = Path(folder)
    start, log = clock(), WorkLog(folder)
    counts = {"logged": 0, "passed": 0, "failed": 0, "incidents": 0, "idle": 0, "stopped": None}
    ledger = Ledger(folder / "ledger.db")
    strikes: dict[str, int] = {}
    skip: set[str] = set()
    try:
        while True:
            if (folder / "STOP").exists():
                counts["stopped"] = "stop file"
            elif clock() - start >= settings["hours"] * 3600.0:
                counts["stopped"] = "hours"
            elif should_stop():
                counts["stopped"] = "stopped"
            if counts["stopped"]:
                return counts
            fp = None
            try:
                intake_backlog(folder, ledger, settings)
                task = pick(ledger, clock(), skip, families)
                if task is None:
                    counts["idle"] += 1
                    sleep(settings["idle_poll_seconds"])
                    continue
                fp, began = task["fingerprint"], clock()
                reply = ask(task)
                result = grade(task, reply, lambda program, timeout: run_check(program, timeout, fp), settings)
                row = {"time": clock(), "fingerprint": fp, "family": task["family"], "kind": task["kind"],
                       "attempt": task["attempts"] + 1, "scheduled": task["due_reason"], "build": build,
                       "goal": task["payload"]["prompt"], "reply": reply, **result,
                       "seconds": round(clock() - began, 3)}
                log.append(row)
                ledger.record(fp, result["verdict"], row["time"], settings)
            except Exception as exc:
                counts["incidents"] += 1
                error = f"{type(exc).__name__}: {exc}"
                if fp:
                    strikes[fp] = strikes.get(fp, 0) + 1
                    if strikes[fp] >= settings["incident_cap"]:
                        skip.add(fp)
                        error += f" (set aside for the rest of this run after {strikes[fp]} incidents)"
                _append_lines(folder / "incidents.jsonl", [json.dumps({"time": clock(), "fingerprint": fp, "error": error})])
                sleep(settings["incident_pause_seconds"])
                continue
            counts["logged"] += 1
            counts["passed" if result["verdict"] == "pass" else "failed"] += 1
            emit("learn_task", fingerprint=fp, family=task["family"], attempt=row["attempt"], verdict=result["verdict"],
                 seconds=row["seconds"])
    finally:
        ledger.close()


# ---- the audit

def audit(folder: Path) -> dict:
    """Phase 1's "Done when" over the work log: every row has a verdict and a grader, and every repeat of a fingerprint
    was scheduled (its reason and time match a replay of next_schedule). A crash re-run (same fingerprint and attempt)
    counts once, as its last row (the one the ledger recorded). Unparseable lines are skipped and counted."""
    folder = Path(folder)
    path = folder / "settings.json"  # read, never written: load_settings would create it in the audited folder
    settings = {**DEFAULTS, **(json.loads(path.read_text(encoding="utf-8")) if path.exists() else {})}
    bad: list = []
    rows = list(WorkLog(folder).rows(bad=bad))
    failures = [] if rows else ["no rows"]
    missing = 0
    for row in rows:
        grader = row.get("grader")
        if row.get("verdict") not in ("pass", "fail") or not (isinstance(grader, dict) and "rank" in grader
                                                               and "name" in grader):
            missing += 1
            failures.append(f"{row.get('fingerprint')} attempt {row.get('attempt')}: no verdict or grader")
    runs: dict = {}
    for row in rows:
        runs[(row.get("fingerprint"), row.get("attempt"))] = row
    by_fp: dict = {}
    for (fp, _), row in runs.items():
        by_fp.setdefault(fp, []).append(row)
    scheduled = unscheduled = 0
    by_family: dict = {}
    for fp, task_rows in by_fp.items():
        attempts = passes = 0
        due = None
        for row in sorted(task_rows, key=lambda r: r.get("time", 0)):
            t = row.get("time", 0)
            if attempts:
                if due[1] is not None and row.get("scheduled") == due[1] and t >= due[0]:
                    scheduled += 1
                else:
                    unscheduled += 1
                    failures.append(f"{fp} attempt {row.get('attempt')}: repeat not scheduled (schedule {due[1]} at "
                                    f"{due[0]}, row {row.get('scheduled')} at {t})")
            attempts += 1
            passes += row.get("verdict") == "pass"
            _, next_due, reason = next_schedule(attempts, passes, row.get("verdict"), t, settings)
            due = (next_due, reason)
            family = by_family.setdefault(row.get("family"), {"attempts": 0, "passes": 0})
            family["attempts"] += 1
            family["passes"] += row.get("verdict") == "pass"
    times = [r["time"] for r in rows if "time" in r]
    return {"rows": len(rows), "tasks": len(by_fp), "repeats_scheduled": scheduled, "repeats_unscheduled": unscheduled,
            "missing_verdict": missing, "truncated": len(bad),
            "hours_covered": round((max(times) - min(times)) / 3600.0, 2) if times else 0.0,
            "by_family": by_family, "failures": failures}


if __name__ == "__main__":
    import sys
    if len(sys.argv) != 3 or sys.argv[1] != "audit":
        sys.exit("usage: python learning.py audit <learning folder>")
    result = audit(Path(sys.argv[2]))
    failures = result.pop("failures")
    print("AUDIT FAILED: " + "\n  ".join(failures) if failures else "AUDIT OK")
    print(json.dumps(result, indent=1))
    sys.exit(1 if failures else 0)
