"""Self-learning, phase 3: the sleep step. Sort the work log into piles, keep verified successes in the example set
(examples.db), and build each night's training set (nights/<night>/{train,heldout}.jsonl).

Files in the learning folder: examples.db, skill_notes.jsonl (failed then fixed), parked.jsonl (failed, never fixed:
for the teacher). The exam (both halves) and the general-ability set are never trained on. Standard library only.
"""
from __future__ import annotations

import hashlib
import json
import random
import re
import shutil
import sqlite3
import time
from datetime import datetime, timezone
from pathlib import Path
from typing import Callable

import builds
import exam
import learning

VERIFIED = {(3, "known_answer"), (1, "tests")}  # (rank, name) of the graders whose pass is a verified success


def _verified(row: dict) -> bool:
    grader = row.get("grader") or {}
    return row.get("verdict") == "pass" and (grader.get("rank"), grader.get("name")) in VERIFIED


def _trim(row: dict) -> str:
    """The shortest working path: a code reply becomes just its passing code block; any other reply is kept as given."""
    if row["grader"]["name"] == "tests":
        return "```python\n" + learning.extract_code(row["reply"]).rstrip("\n") + "\n```"
    return row["reply"]


def _append_new(path: Path, rows: list[dict], key: str = "fingerprint") -> int:
    """Append the rows whose key is not in the file yet; the number appended."""
    seen = {r[key] for r in learning._read_jsonl(path)}
    fresh = [r for r in rows if r[key] not in seen and not seen.add(r[key])]
    learning._append_lines(path, [json.dumps(r) for r in fresh])
    return len(fresh)


# ---- the example set

class Examples:
    """Verified examples, unique by (fingerprint, reply). Every example of the first night that produced any is an
    anchor, kept forever. A fingerprint once held out (heldout = 1) is held out forever: never trained on. version()
    only grows."""

    COLUMNS = ("id", "fingerprint", "family", "prompt", "reply", "grader", "source", "night", "anchor")

    def __init__(self, folder: Path):
        Path(folder).mkdir(parents=True, exist_ok=True)
        self.db = sqlite3.connect(str(Path(folder) / "examples.db"))
        self.db.execute("""CREATE TABLE IF NOT EXISTS examples (id INTEGER PRIMARY KEY AUTOINCREMENT, fingerprint TEXT,
            family TEXT, prompt TEXT, reply TEXT, grader TEXT, source TEXT, night INTEGER, anchor INTEGER,
            UNIQUE (fingerprint, reply))""")
        if "heldout" not in {r[1] for r in self.db.execute("PRAGMA table_info(examples)")}:  # older example sets too
            self.db.execute("ALTER TABLE examples ADD COLUMN heldout INTEGER NOT NULL DEFAULT 0")
        self.db.commit()

    def close(self) -> None:
        self.db.close()

    def add(self, fingerprint: str, family: str, prompt: str, reply: str, grader: str, source: str, night: int) -> bool:
        """False when this fingerprint already has this reply."""
        with self.db:
            (first,) = self.db.execute("SELECT MIN(night) FROM examples").fetchone()
            cur = self.db.execute("INSERT OR IGNORE INTO examples VALUES (NULL, ?, ?, ?, ?, ?, ?, ?, ?, 0)",
                                  (fingerprint, family, prompt, reply, grader, source, night,
                                   int(first is None or first == night)))
        return cur.rowcount == 1

    def version(self) -> int:
        return self.db.execute("SELECT COALESCE(MAX(id), 0) FROM examples").fetchone()[0]

    def _select(self, where: str, args: tuple = ()) -> list[dict]:
        cols = ", ".join(self.COLUMNS)
        return [dict(zip(self.COLUMNS, r)) for r in self.db.execute(f"SELECT {cols} FROM examples WHERE {where} "
                                                                   "ORDER BY id", args)]

    def new_since(self, night: int) -> list[dict]:
        return self._select("night >= ?", (night,))

    def older(self, before_night: int) -> list[dict]:
        return self._select("night < ?", (before_night,))

    def anchors(self) -> list[dict]:
        return self._select("anchor = 1")

    def heldout(self) -> set[str]:
        return {fp for (fp,) in self.db.execute("SELECT fingerprint FROM examples WHERE heldout = 1")}

    def hold_out(self, fingerprints: set[str]) -> None:
        with self.db:
            self.db.executemany("UPDATE examples SET heldout = 1 WHERE fingerprint = ?", [(fp,) for fp in fingerprints])


# ---- the sorter

def sort_log(folder: Path, since: float, night: int, settings: dict | None = None) -> dict:
    """Sort the log rows from `since` on (spec "The sleep step"): verified successes, trimmed, go to the example set; a
    fingerprint that failed (at any time) and then passed in the window becomes one row of skill_notes.jsonl; tasks the
    ledger parked go to parked.jsonl; everything else stays in the log. An exam or general-set item never reaches the
    example set (counted in exam_skipped), so one leak cannot make build_dataset refuse every later night. Running it
    again adds nothing new."""
    folder = Path(folder)
    rows = sorted(learning.WorkLog(folder).rows(bad=[]), key=lambda r: r.get("time", 0))
    piles = {"verified": 0, "examples_added": 0, "skill_notes": 0, "parked": 0, "left_in_log": 0, "exam_skipped": 0}
    unreachable = _exam_keys(folder) | _general_keys(folder, settings or learning.DEFAULTS)
    notes, failed = [], {}
    examples = Examples(folder)
    try:
        for row in rows:
            fp, recent = row.get("fingerprint"), row.get("time", 0) >= since
            if row.get("verdict") != "pass":
                failed[fp] = row
            elif fp in failed and recent:
                notes.append({"fingerprint": fp, "family": row["family"], "prompt": row["goal"],
                              "failing_reply": failed.pop(fp)["reply"], "passing_reply": row["reply"],
                              "time": row["time"]})
            else:
                failed.pop(fp, None)
            if not recent:
                continue
            if _hits({"fingerprint": fp, "prompt": row.get("goal", "")}, unreachable):
                piles["exam_skipped"] += 1
            elif _verified(row):
                piles["verified"] += 1
                piles["examples_added"] += examples.add(fp, row["family"], row["goal"], _trim(row),
                                                        row["grader"]["name"], "student", night)
            else:
                piles["left_in_log"] += 1
    finally:
        examples.close()
    ledger = learning.Ledger(folder / "ledger.db")
    try:
        parked = [{"fingerprint": t["fingerprint"], "family": t["family"], "prompt": t["payload"]["prompt"],
                   "check": t["check"], "attempts": t["attempts"]} for t in ledger.all() if t["state"] == "parked"]
    finally:
        ledger.close()
    piles["skill_notes"] = _append_new(folder / "skill_notes.jsonl", notes)
    piles["parked"] = _append_new(folder / "parked.jsonl", parked)
    return piles


# ---- the dataset builder

def _exam_keys(folder: Path) -> set[str]:
    """Fingerprints and normalised prompts and texts of every exam item, both halves, all families."""
    keys = set()
    for path in folder.glob("exam/*/*.jsonl"):
        for r in learning._read_jsonl(path):
            keys |= {learning.fingerprint(path.parent.name, r["subject"], r["text"], r["check"])[0],
                     learning._norm_text(r["prompt"]), learning._norm_text(r["text"])}
    return keys


def _general_keys(folder: Path, settings: dict) -> set[str]:
    """The same keys for the general set: MMLU-Pro's texts when it is the general set (never queued, kept out anyway),
    else the fallback's queued BBH tasks of the general_bbh_tasks (subjects "<task>/<i>"), which then never train."""
    mmlu = folder / "general" / "mmlu_pro.jsonl"
    if settings.get("general_source") == "mmlu_pro" and mmlu.exists():  # as exam.exam_set decides
        return {learning._norm_text(r["text"]) for r in learning._read_jsonl(mmlu)}
    ledger = learning.Ledger(folder / "ledger.db")
    try:
        tasks = [t for t in ledger.all()
                 if t["family"] == "bbh" and t["subject"].split("/")[0] in settings["general_bbh_tasks"]]
    finally:
        ledger.close()
    return {k for t in tasks for k in (t["fingerprint"], learning._norm_text(t["payload"]["prompt"]),
                                       learning._norm_text(t["payload"].get("text", t["payload"]["prompt"])))}


def _hits(example: dict, keys: set[str]) -> bool:
    return example["fingerprint"] in keys or learning._norm_text(example["prompt"]) in keys


def _even(examples: list[dict], cap: int, rng: random.Random) -> list[dict]:
    """Up to `cap` examples taken round-robin across families (by name), at random within each family."""
    by_family: dict = {}
    for e in examples:
        by_family.setdefault(e["family"], []).append(e)
    queues = [rng.sample(group, len(group)) for _, group in sorted(by_family.items())]
    picked = []
    while queues and len(picked) < cap:
        for queue in queues:
            if len(picked) < cap:
                picked.append(queue.pop())
        queues = [q for q in queues if q]
    return picked


def build_dataset(folder: Path, night: int, settings: dict, rng: random.Random,
                  first_new: int | None = None) -> tuple[Path, Path, dict]:
    """The new examples, those of nights first_new (default: this night) on, one per fingerprint (the latest), capped at
    train_cap evenly across families; heldout_fraction of them held out, recorded in the example set and never trained
    on, that night or later; mixed with older examples (replay_fraction x the new count) and anchors (anchor_fraction x
    the new count), none sharing a held-out fingerprint. General-set items are left out before sampling. Raises
    ValueError, writing nothing, when any example in reach is an exam item."""
    folder = Path(folder)
    first_new = night if first_new is None else first_new
    exam, general = _exam_keys(folder), _general_keys(folder, settings)
    examples = Examples(folder)
    try:
        new, older, anchors = examples.new_since(first_new), examples.older(first_new), examples.anchors()
        version, held_before = examples.version(), examples.heldout()
    finally:
        examples.close()
    leaked = [e for e in new + older if _hits(e, exam)]
    if leaked:
        raise ValueError(f"exam item in the example set (fingerprint {leaked[0]['fingerprint']}): refusing to build")
    excluded = {e["id"] for e in new + older if _hits(e, general)}
    new = list({e["fingerprint"]: e for e in new if e["id"] not in excluded and e["fingerprint"] not in held_before}
               .values())
    picked = _even(new, settings["train_cap"], rng)
    heldout = rng.sample(picked, round(len(picked) * settings["heldout_fraction"]))
    held_fps = {e["fingerprint"] for e in heldout} | held_before
    train = [e for e in picked if e["fingerprint"] not in held_fps]
    used = {e["id"] for e in picked}
    anchor_pool = [e for e in anchors if e["id"] not in used | excluded and e["fingerprint"] not in held_fps]
    anchor_ids = {e["id"] for e in anchor_pool}
    replay_pool = [e for e in older if e["id"] not in used | excluded | anchor_ids and e["fingerprint"] not in held_fps]
    replay = rng.sample(replay_pool, min(round(len(picked) * settings["replay_fraction"]), len(replay_pool)))
    anchored = rng.sample(anchor_pool, min(round(len(picked) * settings["anchor_fraction"]), len(anchor_pool)))
    train += replay + anchored
    rng.shuffle(train)
    slipped = [e for e in train + heldout if _hits(e, exam) or _hits(e, general)]
    if slipped:  # cannot happen after the filters above; the last guard before anything is written
        raise ValueError(f"exam or general item in the dataset (fingerprint {slipped[0]['fingerprint']})")

    def rows(chosen: list[dict]) -> list[dict]:
        return [{"messages": [{"role": "user", "content": e["prompt"]}, {"role": "assistant", "content": e["reply"]}],
                 "family": e["family"], "fingerprint": e["fingerprint"]} for e in chosen]

    out = folder / "nights" / str(night)
    train_path, heldout_path = out / "train.jsonl", out / "heldout.jsonl"
    learning._write_jsonl(train_path, rows(train))
    learning._write_jsonl(heldout_path, rows(heldout))
    examples = Examples(folder)
    try:
        examples.hold_out({e["fingerprint"] for e in heldout})
    finally:
        examples.close()
    by_family: dict = {}
    for e in picked:
        by_family[e["family"]] = by_family.get(e["family"], 0) + 1
    return train_path, heldout_path, {"new": len(picked), "train": len(train), "heldout": len(heldout),
                                      "replay": len(replay), "anchors": len(anchored), "excluded_general": len(excluded),
                                      "new_by_family": by_family, "examples_version": version}


# ---- the night (spec "The sleep step", steps 1-3 and 5-11; step 4, the teacher, is phase 4)
#
# deps: {"unload": () -> None, "ask_for": (adapter path or None: the base) -> (prompt -> reply),
#        "run_check": (program, timeout) -> (exit code or None, output), "trainer": training.train-shaped,
#        "emit": (event, **data) -> None (optional)}; three_night_test also takes "work": (family) -> None.

MIN_TRAIN_SECONDS = 60  # less time than this before the deadline: training is skipped as out of time


class _Stop(Exception):
    """Ends the night at a step boundary (out of time, or the STOP file); the live build stays."""


class _Failed(Exception):
    """A failed night (the trainer, the dataset guard): the live build stays."""


def exam_items(samples: dict) -> dict:
    """exam.exam_set's samples as three flat lists: hidden and visible (families by name), general."""
    flat = {half: [i for family in sorted(samples[half]) for i in samples[half][family]] for half in ("hidden", "visible")}
    return {**flat, "general": samples["general"]}


def exam_build(ask: Callable[[str], str], items: dict, run_check, settings: dict) -> dict:
    return {half: exam.run_exam(ask, items[half], run_check, settings) for half in ("hidden", "visible", "general")}


def _cache_path(store: builds.Builds, build_id: str | None, items: dict) -> Path:
    """The base's key carries its GGUF's head hash: a changed base is scored afresh."""
    ids = sorted(i["id"] for half in items.values() for i in half)
    name = build_id or f"base-{learning.build_id(store.profile)['gguf_sha256_head'][:16]}"
    return store.root / "exam-cache" / f"{name}-{hashlib.sha256(chr(10).join(ids).encode()).hexdigest()[:16]}.json"


def _cache(path: Path, results: dict) -> dict:
    """Store an exam's results, unless a question errored: an error is no answer and must not be read back as one."""
    if not any("error" in r for half in results.values() for r in half.values()):
        path.parent.mkdir(parents=True, exist_ok=True)
        builds._write_json(path, results)
    return results


def live_exam(store: builds.Builds, deps: dict, items: dict, settings: dict) -> tuple[dict, str | None]:
    """(the live build's exam results, its id or None for the base): scored once per build and question set, then read
    from <builds>/exam-cache/."""
    live = store.live()
    build_id = live["build_id"] if live else None
    path = _cache_path(store, build_id, items)
    if path.exists():
        return json.loads(path.read_text(encoding="utf-8")), build_id
    ask = deps["ask_for"](live["adapter"] if live else None)
    return _cache(path, exam_build(ask, items, deps["run_check"], settings)), build_id


def _candidate(folder: Path, deps: dict, settings: dict, profile: dict, store: builds.Builds, night: int,
               dataset: Path, version: int | None, report: dict, check: Callable[[str], float | None],
               promote: bool = True) -> None:
    """Steps 6-9: train a fresh adapter into a staged build (given at most the time left before the deadline), keep only
    adapter.gguf and train.json, exam it against the live build, gate, and mark it READY (gate verdict in the manifest)
    and promote it when the gate passes, else mark it rejected (manifest kept, adapter deleted)."""
    build_id, path = store.stage(night)
    report["build"] = build_id
    left = check("train")
    minutes = settings["trainer_timeout_minutes"]
    if left is not None:
        if left < MIN_TRAIN_SECONDS:
            raise _Stop(f"out of time before train ({left:.0f} s left, {MIN_TRAIN_SECONDS} s needed)")
        minutes = min(minutes, left / 60)
    result = deps["trainer"](profile, dataset, path / "work", path / "train.log",
                             {**settings, "trainer_timeout_minutes": minutes})
    report["train"] = {"ok": result["ok"], "error": result["error"], "seconds": result["seconds"],
                       "metrics": result["metrics"]}
    if not result["ok"]:
        raise _Failed(result["error"])
    check("export")
    for name in ("adapter.gguf", "train.json"):
        shutil.move(str(path / "work" / name), str(path / name))
    shutil.rmtree(path / "work")
    manifest = {"base_gguf": Path(profile["gguf"]).name, "base_sha256_head": learning.build_id(profile)["gguf_sha256_head"],
                "example_set_version": version, "recipe": profile["recipe"], "night": night, "train": result["metrics"]}
    builds._write_json(path / "manifest.json", manifest)  # no READY yet: a stop from here on leaves it for diagnosis
    items = exam_items(exam.exam_set(folder, settings))
    check("exam")
    live_results, live_id = live_exam(store, deps, items, settings)
    check("exam")
    cand_results = exam_build(deps["ask_for"](str(path / "adapter.gguf")), items, deps["run_check"], settings)
    check("gate")
    verdict = exam.gate(live_results, cand_results, settings)
    report["exam"] = verdict["scores"]
    report["gate"] = {"pass": verdict["pass"], "rules": verdict["rules"], "dropped": verdict["dropped"]}
    final = {**manifest, "scores": verdict["scores"],
             "gate": {"verdict": "passed" if verdict["pass"] else "rejected", "against": live_id,
                      "rules": verdict["rules"], "dropped": verdict["dropped"]}}
    if verdict["pass"]:
        store.ready(build_id, final)
        _cache(_cache_path(store, build_id, items), cand_results)
    else:
        store.reject(build_id, final)
    if verdict["pass"] and promote:
        store.promote(build_id)
        report.update(outcome="promoted", reason=f"build {build_id} passed the gate and is live")
        try:
            report["pruned"] = store.prune(settings["keep_builds"])
        except Exception as e:  # the new build is live all the same
            report["errors"].append(f"prune: {type(e).__name__}: {e}")
    else:
        failed = [name for name, rule in verdict["rules"].items() if not rule["ok"]]
        report.update(outcome="discarded", reason=f"build {build_id} " + (
            f"failed the gate ({', '.join(failed)})" if failed else "passed the gate but was not promoted"))


def _tidy(folder: Path, settings: dict, now: float) -> int:
    """Step 10: expire old feed claims and replaced page claims. No knowledge base yet: nothing to tidy."""
    if not (folder / "knowledge.db").exists():
        return 0
    import knowledge  # here: only the tidy needs it
    kb = knowledge.Knowledge(folder)
    try:
        cutoff = datetime.fromtimestamp(now - settings["claim_expiry_days"] * learning.DAY_SECONDS, timezone.utc)
        return kb.expire(cutoff.isoformat(timespec="seconds"))
    finally:
        kb.close()


def _markdown(r: dict) -> str:
    lines = [f"# Night {r['night']}: {r['outcome']}", "", r["reason"], ""]
    if r.get("piles"):
        lines.append("- Piles: " + ", ".join(f"{k.replace('_', ' ')} {v}" for k, v in r["piles"].items()))
    if r.get("dataset"):
        d = r["dataset"]
        lines.append(f"- Training set: {d['new']} new examples, {d['train']} trained on (replay {d['replay']}, anchors "
                     f"{d['anchors']}), {d['heldout']} held out")
    if r.get("train"):
        lines.append(f"- Training: {'ok' if r['train']['ok'] else r['train']['error']}, loss "
                     f"{r['train']['metrics'].get('final_loss')}, {r['train']['seconds']} s")
    if r.get("exam"):
        live, cand = r["exam"]["live"], r["exam"]["cand"]
        lines += ["", "| Family | Live hidden | Candidate hidden | Live visible | Candidate visible |", "|---|---|---|---|---|"]
        for f in sorted(set(live["families"]) | set(cand["families"])):
            lines.append(f"| {f} | {live['families'].get(f, 0):.1f} | {cand['families'].get(f, 0):.1f} | "
                         f"{live['visible_families'].get(f, 0):.1f} | {cand['visible_families'].get(f, 0):.1f} |")
        lines += ["", f"- General: live {live['general']:.1f}, candidate {cand['general']:.1f}; gap live {live['gap']:.1f}, "
                      f"candidate {cand['gap']:.1f}"]
    if r.get("gate"):
        lines.append("- Gate: " + "; ".join(f"{name} {'ok' if rule['ok'] else 'FAILED'} "
                                           f"({rule.get('value', rule.get('p'))} vs {rule['threshold']})"
                                           for name, rule in r["gate"]["rules"].items())
                     + (f"; {r['gate']['dropped']} errored questions left out" if r["gate"].get("dropped") else ""))
    lines.append(f"- Live build: {r['live_before'] or 'base'} -> {r['live_after'] or 'base'}")
    lines += [f"- Error: {e}" for e in r["errors"]]
    return "\n".join(lines) + "\n"


TRAINED = ("promoted", "discarded")  # night outcomes whose examples were trained on and gated


def _first_new(folder: Path) -> int:
    """The first night whose examples are new: the one after the last night that trained and gated a build. A failed,
    skipped, stopped or out-of-time night does not count, so its examples are new again the next night."""
    trained = [int(p.parent.name) for p in Path(folder).glob("nights/*/night.json")
               if json.loads(p.read_text(encoding="utf-8")).get("outcome") in TRAINED]
    return max(trained, default=0) + 1


def run_night(folder: Path, deps: dict, settings: dict, clock: Callable[[], float] = time.time,
              deadline: float | None = None) -> dict:
    """One night: unload, sort the log, build the training set, train, export, exam, gate, promote or discard, tidy the
    knowledge base, report. Each step boundary checks the deadline and the STOP file. A trainer failure, a refused
    dataset, any error, running out of time or STOP ends the night with the live build unchanged; it is all in the report
    (reports/night-<YYYYMMDD>-<n>.json and .md), which is returned."""
    folder = Path(folder)
    emit = deps.get("emit") or (lambda event, **data: None)
    profile = learning.load_profile(folder, settings)
    store = builds.Builds(folder, profile)
    done = [int(p.name) for p in (folder / "nights").glob("*") if p.is_dir() and p.name.isdigit()]
    night = max(done, default=0) + 1
    previous = folder / "nights" / str(night - 1) / "night.json"
    prior = json.loads(previous.read_text(encoding="utf-8")) if previous.exists() else {}
    since = prior.get("end") or prior.get("start") or 0.0
    started = clock()
    live_before = store.live()
    report = {"night": night, "since": since, "started": started, "deadline": deadline, "outcome": None, "reason": "",
              "live_before": live_before["build_id"] if live_before else None, "piles": None, "dataset": None,
              "build": None, "train": None, "exam": None, "gate": None, "pruned": [], "kb_expired": None, "errors": []}
    record = folder / "nights" / str(night) / "night.json"
    record.parent.mkdir(parents=True, exist_ok=True)
    builds._write_json(record, {"night": night, "since": since, "start": started, "end": None})

    def check(step: str) -> float | None:
        """Raises _Stop on STOP or past the deadline; else the seconds left (None: no deadline)."""
        if (folder / "STOP").exists():
            raise _Stop(f"stopped before {step} (STOP file)")
        now = clock()
        if deadline is not None and now >= deadline:
            raise _Stop(f"out of time before {step}")
        emit("night_step", night=night, step=step)
        return None if deadline is None else deadline - now

    try:
        check("unload")
        deps["unload"]()
        check("sort")
        report["piles"] = sort_log(folder, since, night, settings)
        check("dataset")
        try:
            train_path, _, stats = build_dataset(folder, night, settings, random.Random(night), _first_new(folder))
        except ValueError as e:
            raise _Failed(f"the training set was refused: {e}") from e
        report["dataset"] = stats
        if stats["new"] < settings["train_min_examples"]:
            report.update(outcome="skipped", reason=f"not enough examples: {stats['new']} new, "
                                                    f"{settings['train_min_examples']} needed; training skipped")
        else:
            _candidate(folder, deps, settings, profile, store, night, train_path, stats["examples_version"], report, check)
        check("tidy")
        report["kb_expired"] = _tidy(folder, settings, clock())
    except _Stop as e:
        report.update(outcome="out of time" if "out of time" in str(e) else "stopped", reason=str(e))
    except _Failed as e:
        report.update(outcome="failed", reason=str(e))
        report["errors"].append(str(e))
    except Exception as e:
        report.update(outcome="failed", reason=f"the night stopped on an error: {type(e).__name__}: {e}")
        report["errors"].append(f"{type(e).__name__}: {e}")
    finally:
        try:
            deps["unload"]()  # the exam's servers; the next day loads the live build again
        except Exception as e:
            report["errors"].append(f"unload: {type(e).__name__}: {e}")
    live_after = store.live()
    unchanged = (live_after or {}).get("build_id") == report["live_before"]
    if report["outcome"] in ("failed", "out of time", "stopped") and unchanged:
        report["reason"] += "; the live build is unchanged"
    report.update(live_after=live_after["build_id"] if live_after else None, ended=clock())
    builds._write_json(record, {"night": night, "since": since, "start": started, "end": report["ended"],
                                "outcome": report["outcome"]})
    reports = folder / "reports"
    reports.mkdir(parents=True, exist_ok=True)
    name = f"night-{datetime.fromtimestamp(started).strftime('%Y%m%d')}-{night}"
    builds._write_json(reports / f"{name}.json", report)
    (reports / f"{name}.md").write_text(_markdown(report), encoding="utf-8")
    emit("night_report", night=night, outcome=report["outcome"], reason=report["reason"])
    return report


# ---- the three-night test (phase 3's Done when)

def corrupt(reply: str) -> str:
    """A wrong answer for the deliberately bad build: code keeps its def lines with every body replaced by pass;
    otherwise every number moves by one and every option letter moves on one; anything else becomes "none"."""
    if "```" in reply:
        defs = re.findall(r"^[ \t]*def .*:[ \t]*$", reply, re.M)
        body = "\n".join(f"{d}\n{d[:len(d) - len(d.lstrip())]}    pass" for d in defs) or "pass"
        return f"```python\n{body}\n```"
    wrong = re.sub(r"\d+", lambda m: str(int(m.group()) + 1), reply)
    wrong = re.sub(r"\(([A-Za-z])\)", lambda m: f"({chr((ord(m.group(1).lower()) - 96) % 26 + 97)})", wrong)
    return wrong if wrong != reply else "The answer is none."


def _bad_build(folder: Path, deps: dict, settings: dict, profile: dict, store: builds.Builds, night: int) -> dict:
    source = folder / "nights" / str(night) / "train.jsonl"
    if not source.exists():
        return {"pass": False, "reason": f"night {night} wrote no training set to corrupt"}
    rows = learning._read_jsonl(source)
    for row in rows:
        for m in row["messages"]:
            if m["role"] == "assistant":
                m["content"] = corrupt(m["content"])
    bad = folder / "three-night-test" / "bad-train.jsonl"
    learning._write_jsonl(bad, rows)
    before = store.live()
    report = {"errors": []}
    _candidate(folder, deps, settings, profile, store, night, bad, None, report, lambda step: None, promote=False)
    after = store.live()
    unchanged = (before or {}).get("build_id") == (after or {}).get("build_id")
    rejected = report["gate"] is not None and not report["gate"]["pass"]
    return {"pass": rejected and unchanged, "build": report["build"], "gate": report["gate"], "live_unchanged": unchanged,
            "reason": "rejected by the gate" if rejected else "the gate passed the deliberately bad build"}


def _rollback(folder: Path, deps: dict, settings: dict, store: builds.Builds, items: dict) -> dict:
    before = store.live()
    if before is None:
        return {"pass": False, "reason": "no promoted build to roll back"}
    parent = before.get("parent")
    store.rollback()
    after = store.live()
    now_live = after["build_id"] if after else None
    cache = _cache_path(store, parent, items)
    if not cache.exists():
        return {"pass": False, "live_before": before["build_id"], "parent": parent, "live": now_live,
                "reason": "no cached exam of the parent build to compare with"}
    cached = json.loads(cache.read_text(encoding="utf-8"))
    cached = {**cached["hidden"], **cached["general"]}
    sample = sorted(items["hidden"] + items["general"], key=lambda i: i["id"])[:30]
    rescored = exam.run_exam(deps["ask_for"](after["adapter"] if after else None), sample, deps["run_check"], settings)
    disagree = sum(rescored[i["id"]]["ok"] != cached[i["id"]]["ok"] for i in sample)
    rate = disagree / len(sample) if sample else 0.0
    runs = sorted((folder / "reports").glob("calibrate-*.json"))
    calibrated = json.loads(runs[-1].read_text(encoding="utf-8"))["pairs"][0]["rate"] if runs else None
    same = disagree == 0 or calibrated is not None and rate <= calibrated
    return {"pass": now_live == parent and same, "live_before": before["build_id"], "parent": parent, "live": now_live,
            "sample": len(sample), "identical": disagree == 0, "disagree": disagree, "rate": rate,
            "calibrated_rate": calibrated}


def three_night_test(folder: Path, deps: dict, settings: dict, families: list[str],
                     clock: Callable[[], float] = time.time) -> dict:
    """Night 0 scores the base (cached); nights A, B and C each work one family (deps["work"]) then sleep. PASS per
    condition: A's hidden score after night C is at most forget_tolerance points below its score after night A; a build
    trained on night A's data with every answer made wrong is rejected; rollback makes night C's parent live and serving
    it reproduces its cached exam on a 30-item sample (or within the calibrated same-build disagreement).
    Writes <folder>/three-night-test.json."""
    folder = Path(folder)
    profile = learning.load_profile(folder, settings)
    store = builds.Builds(folder, profile)
    items = exam_items(exam.exam_set(folder, settings))
    sleep_h = learning.time_split(settings)[2]
    live_exam(store, deps, items, settings)
    nights, a_scores = [], []
    for family in families:
        deps["work"](family)
        nights.append(run_night(folder, deps, settings, clock, clock() + sleep_h * 3600 if sleep_h else None))
        a_scores.append(exam.score(live_exam(store, deps, items, settings)[0])["families"].get(families[0]))
    a_first, a_last, tolerance = a_scores[0], a_scores[-1], settings["forget_tolerance"]
    conditions = {"forget": {"pass": a_first is not None and a_last is not None and a_first - a_last <= tolerance,
                             "family": families[0], "after_first_night": a_first, "after_last_night": a_last,
                             "tolerance": tolerance}}
    for name, run in (("bad_build", lambda: _bad_build(folder, deps, settings, profile, store, nights[0]["night"])),
                      ("rollback", lambda: _rollback(folder, deps, settings, store, items))):
        try:
            conditions[name] = run()
        except Exception as e:
            conditions[name] = {"pass": False, "reason": f"{type(e).__name__}: {e}"}
    deps["unload"]()
    verdict = {"pass": all(c["pass"] for c in conditions.values()), "conditions": conditions, "families": families,
               "nights": [{k: n[k] for k in ("night", "outcome", "reason", "build", "live_after")} for n in nights]}
    builds._write_json(folder / "three-night-test.json", verdict)
    return verdict
