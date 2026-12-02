"""Tests for learning.py (self-learning phase 1). Temp folders and fakes only: no network, GPU or sandbox."""
import json
import re
import tempfile
import unittest
import unittest.mock
from pathlib import Path

import learning

DAY = 86400.0


def answer_task(fp: str, family: str = "gsm8k", source: str = "gsm8k", kind: str | None = None) -> dict:
    return {"fingerprint": fp, "kind": kind or family, "family": family, "subject": fp, "input_version": "v" + fp,
            "source": source, "payload": {"prompt": "What is 2+2?"}, "check": {"type": "answer", "answer": "4"}}


class TempFolder(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.folder = Path(self._tmp.name)
        self.addCleanup(self._tmp.cleanup)

    def ledger(self) -> "learning.Ledger":
        ledger = learning.Ledger(self.folder / "ledger.db")
        self.addCleanup(ledger.close)
        return ledger


class SettingsLedgerWorkLog(TempFolder):
    def test_settings_defaults_written_and_user_values_win(self):
        settings = learning.load_settings(self.folder)
        self.assertEqual(settings, learning.DEFAULTS)
        written = json.loads((self.folder / "settings.json").read_text(encoding="utf-8"))
        self.assertEqual(written, learning.DEFAULTS)
        (self.folder / "settings.json").write_text(json.dumps({"retry_cap": 5}), encoding="utf-8")
        settings = learning.load_settings(self.folder)
        self.assertEqual(settings["retry_cap"], 5)
        self.assertEqual(settings["recheck_days"], [1, 7, 30])

    def test_ledger_add_refuses_known_fingerprint(self):
        ledger = self.ledger()
        self.assertTrue(ledger.add(answer_task("a")))
        self.assertFalse(ledger.add(answer_task("a")))
        task = ledger.get("a")
        self.assertEqual((task["state"], task["attempts"], task["check"]), ("queued", 0, {"type": "answer", "answer": "4"}))
        self.assertIsNone(ledger.get("missing"))
        self.assertEqual(len(ledger.all()), 1)

    def test_pass_schedules_rechecks_1_7_30_days(self):
        ledger, settings, t = self.ledger(), dict(learning.DEFAULTS), 1_000_000.0
        ledger.add(answer_task("a"))
        ledger.record("a", "pass", t, settings)
        task = ledger.get("a")
        self.assertEqual((task["state"], task["next_due"], task["due_reason"]), ("passed", t + DAY, "recheck"))
        self.assertEqual(ledger.due(t + DAY - 1), [])
        self.assertEqual([d["fingerprint"] for d in ledger.due(t + DAY)], ["a"])
        ledger.record("a", "pass", t + DAY, settings)
        self.assertEqual(ledger.get("a")["next_due"], t + 7 * DAY)
        ledger.record("a", "pass", t + 7 * DAY, settings)
        self.assertEqual(ledger.get("a")["next_due"], t + 30 * DAY)
        ledger.record("a", "pass", t + 30 * DAY, settings)
        task = ledger.get("a")
        self.assertEqual((task["state"], task["next_due"], task["passes"], task["attempts"]), ("passed", None, 4, 4))
        self.assertEqual(ledger.due(t + 1000 * DAY), [])

    def test_fail_retries_then_parks_at_cap(self):
        ledger, settings, t = self.ledger(), dict(learning.DEFAULTS), 1_000_000.0
        ledger.add(answer_task("a"))
        ledger.record("a", "fail", t, settings)
        task = ledger.get("a")
        self.assertEqual((task["state"], task["next_due"], task["due_reason"]), ("failed", t + DAY, "retry"))
        ledger.record("a", "fail", t + DAY, settings)
        self.assertEqual(ledger.get("a")["state"], "failed")
        ledger.record("a", "fail", t + 2 * DAY, settings)
        task = ledger.get("a")
        self.assertEqual((task["state"], task["next_due"], task["attempts"], task["last_verdict"]),
                         ("parked", None, 3, "fail"))
        self.assertEqual(ledger.due(t + 1000 * DAY), [])

    def test_worklog_rows_span_days_in_order(self):
        log = learning.WorkLog(self.folder)
        log.append({"time": 2 * DAY + 5, "n": 3})
        log.append({"time": 0.0, "n": 1})
        log.append({"time": 0.0 + 60, "n": 2})
        self.assertEqual(sorted(p.name for p in (self.folder / "log").iterdir()), ["1970-01-01.jsonl", "1970-01-03.jsonl"])
        self.assertEqual([r["n"] for r in learning.WorkLog(self.folder).rows()], [1, 2, 3])


GSM8K_TRAIN = [{"question": "Tom has 3 apples and buys 4. How many?", "answer": "3+4=7\n#### 7"},
               {"question": "A farm sells 1,000 eggs and 200 more. How many?", "answer": "so\n#### 1,200"},
               {"question": "  tom has 3 APPLES and buys 4.   How many?", "answer": "#### 7"},  # duplicate of row 0
               {"question": "Sam reads 5 pages a day for 6 days. How many pages?", "answer": "#### 30"}]  # exam copy
GSM8K_TEST = [{"question": "Sam reads 5 pages a day for 6 days. How many pages?", "answer": "#### 30"},
              {"question": "Ann has 9 pens and loses 2. How many left?", "answer": "#### 7"}]
MBPP_IDS = [1, 2, 11, 12, 13, 510, 511]


def jsonl(rows: list[dict]) -> bytes:
    return "".join(json.dumps(r) + "\n" for r in rows).encode()


def mbpp_row(i: int) -> dict:
    return {"task_id": i, "text": f"Write a function f{i} that returns {i}.", "code": f"def f{i}():\n    return {i}",
            "test_list": [f"assert f{i}() == {i}", f"assert f{i}() > -1", f"assert f{i}() != None"],
            "test_setup_code": "", "challenge_test_list": []}


def fake_files(gsm8k_train: list[dict] = GSM8K_TRAIN) -> dict:
    files = {}
    for source in learning.SOURCES:
        for url in source["urls"]:
            if source["family"] == "gsm8k":
                files[url] = jsonl(gsm8k_train if url.endswith("train.jsonl") else GSM8K_TEST)
            elif source["family"] == "bbh":
                task = url.rsplit("/", 1)[1][:-len(".json")]
                files[url] = json.dumps({"examples": [{"input": f"{task} puzzle number {i}", "target": "(A)"}
                                                      for i in range(10)]}).encode()
            else:
                files[url] = jsonl([mbpp_row(i) for i in MBPP_IDS])
    files.update(mmlu_pages())
    return files


def mmlu_pages(n: int = 150) -> dict:
    """The datasets-server rows API's pages (100 rows each) for n MMLU-Pro questions with 4 to 10 options."""
    rows = [{"row_idx": i, "truncated_cells": [],
             "row": {"question_id": 70 + i, "question": f"Which is option {i % 4}?",
                     "options": [f"choice {k}" for k in range(4 + i % 7)], "answer": "ABCD"[i % 4],
                     "answer_index": i % 4, "category": ("law", "math")[i % 2], "src": "ori_mmlu"}} for i in range(n)]
    return {learning.MMLU_PRO_ROWS.format(offset=o): json.dumps(
        {"features": [], "rows": rows[o:o + 100], "num_rows_total": n, "num_rows_per_page": 100, "partial": False}).encode()
        for o in range(0, n, 100)}


class Importer(TempFolder):
    NOW = 1_800_000_000.0

    def run_import(self, folder: Path | None = None, files: dict | None = None) -> dict:
        files = files or fake_files()
        return learning.import_sets(folder or self.folder, fetch=lambda url: files[url], now=self.NOW)

    def exam_rows(self, folder: Path, family: str, half: str) -> list[dict]:
        path = folder / "exam" / family / f"{half}.jsonl"
        return [json.loads(l) for l in path.read_text(encoding="utf-8").splitlines()]

    def exam_bytes(self, folder: Path) -> dict:
        return {str(p.relative_to(folder)): p.read_bytes() for p in sorted((folder / "exam").rglob("*.jsonl"))}

    def test_import_splits_exam_before_queueing(self):
        result = self.run_import()
        self.assertEqual(len(learning.SOURCES[1]["urls"]), 27)
        tasks = self.ledger().all()
        prompts = [t["payload"]["prompt"] for t in tasks]
        for family, exam_size in (("gsm8k", 2), ("bbh", 27 * 3), ("mbpp", 4)):
            exam = self.exam_rows(self.folder, family, "visible") + self.exam_rows(self.folder, family, "hidden")
            self.assertEqual(len(exam), exam_size, family)
            self.assertEqual(result[family]["exam_visible"] + result[family]["exam_hidden"], exam_size)
            for row in exam:
                self.assertFalse(any(row["text"] in p for p in prompts), row["text"])
        self.assertEqual(result["gsm8k"], {"tasks": 2, "exam_visible": 1, "exam_hidden": 1, "duplicates": 1})
        self.assertNotIn("train/3", {t["subject"] for t in tasks})  # a train copy of an exam question
        self.assertEqual(result["bbh"]["tasks"], 27 * 7)
        self.assertEqual(sorted(t["subject"] for t in tasks if t["family"] == "mbpp"), ["1", "2", "511"])
        eggs = next(t for t in tasks if "eggs" in t["payload"]["prompt"])
        self.assertEqual(eggs["check"], {"type": "answer", "answer": "1200"})
        self.assertTrue(eggs["payload"]["prompt"].endswith("Finish with: The answer is <answer>."))
        mbpp = next(t for t in tasks if t["subject"] == "511")
        self.assertEqual(mbpp["check"], {"type": "tests", "code": "\n".join(mbpp_row(511)["test_list"]), "setup": ""})
        self.assertIn("assert f511() == 511", mbpp["payload"]["prompt"])
        navigate = next(t for t in tasks if t["family"] == "bbh" and t["subject"].startswith("navigate/"))
        self.assertEqual((navigate["kind"], navigate["source"]), ("bbh", "bbh"))

    def test_exam_halves_are_disjoint_and_stable(self):
        other = self.folder / "other"
        self.run_import(self.folder / "one")
        self.run_import(other)
        self.assertEqual(self.exam_bytes(self.folder / "one"), self.exam_bytes(other))
        for family in ("gsm8k", "bbh", "mbpp"):
            visible = {r["subject"] for r in self.exam_rows(other, family, "visible")}
            hidden = {r["subject"] for r in self.exam_rows(other, family, "hidden")}
            self.assertFalse(visible & hidden, family)
            self.assertLessEqual(abs(len(visible) - len(hidden)), 1, family)

    def test_reimport_adds_nothing_and_keeps_exam(self):
        self.run_import()
        before, tasks_before = self.exam_bytes(self.folder), len(self.ledger().all())
        # Changed exam settings must not move the existing exam: its files are the truth once written.
        (self.folder / "settings.json").write_text(json.dumps({"exam_seed": 7, "exam_fraction": 0.5}), encoding="utf-8")
        result = self.run_import()
        self.assertEqual({f: result[f]["tasks"] for f in ("gsm8k", "bbh", "mbpp")}, {"gsm8k": 0, "bbh": 0, "mbpp": 0})
        self.assertEqual(self.exam_bytes(self.folder), before)
        self.assertEqual(len(self.ledger().all()), tasks_before)

    def test_changed_item_is_new_task(self):
        self.run_import()
        ledger = self.ledger()
        old = next(t for t in ledger.all() if t["subject"] == "train/1")
        changed = [GSM8K_TRAIN[0], dict(GSM8K_TRAIN[1], question="A farm sells 1,000 eggs and 300 more.")] + GSM8K_TRAIN[2:]
        result = self.run_import(files=fake_files(changed))
        self.assertEqual(result["gsm8k"]["tasks"], 1)
        rows = [t for t in ledger.all() if t["subject"] == "train/1"]
        self.assertEqual(len(rows), 2)
        self.assertEqual(ledger.get(old["fingerprint"]), old)
        new = next(t for t in rows if t["fingerprint"] != old["fingerprint"])
        self.assertNotEqual(new["input_version"], old["input_version"])

    def test_manifest_records_licence_and_sha256(self):
        import hashlib
        files = fake_files()
        self.run_import(files=files)
        manifest = json.loads((self.folder / "problem-sets" / "manifest.json").read_text(encoding="utf-8"))
        manifest.pop(learning.MMLU_PRO_ROWS)  # the general set: one entry for all its pages (its own test)
        self.assertEqual(set(manifest), set(files) - set(mmlu_pages()))
        for url, entry in manifest.items():
            self.assertEqual(entry["sha256"], hashlib.sha256(files[url]).hexdigest())
            self.assertEqual(entry["fetched"], "2027-01-15")
            self.assertEqual((self.folder / "problem-sets" / entry["file"]).read_bytes(), files[url])
        licences = {e["family"]: e["licence"] for e in manifest.values()}
        self.assertEqual(licences, {"gsm8k": "MIT", "bbh": "MIT", "mbpp": "CC BY 4.0"})

    def test_import_general_pages_and_writes_manifest(self):
        import hashlib
        pages, fetched = mmlu_pages(), []
        sets = self.folder / "problem-sets"
        sets.mkdir()
        (sets / "manifest.json").write_text(json.dumps({"earlier": {"family": "gsm8k"}}), encoding="utf-8")
        result = learning.import_general(self.folder, fetch=lambda url: fetched.append(url) or pages[url], now=self.NOW)
        self.assertEqual(fetched, list(pages))  # both pages, each once, in order
        path = self.folder / "general" / "mmlu_pro.jsonl"
        rows = [json.loads(l) for l in path.read_text(encoding="utf-8").splitlines()]
        self.assertEqual((len(rows), result["rows"]), (150, 150))
        self.assertEqual(rows[1], {"subject": "mmlu_pro/71", "category": "math", "check": {"type": "answer", "answer": "B"},
                                   "text": "Which is option 1?\nOptions:\n(A) choice 0\n(B) choice 1\n(C) choice 2\n"
                                           "(D) choice 3\n(E) choice 4"})
        self.assertEqual(rows[-1]["subject"], "mmlu_pro/219")
        manifest = json.loads((sets / "manifest.json").read_text(encoding="utf-8"))
        self.assertEqual(manifest["earlier"], {"family": "gsm8k"})
        entry = manifest[learning.MMLU_PRO_ROWS]
        self.assertEqual((entry["family"], entry["licence"], entry["fetched"], entry["rows"]),
                         ("general", "MIT", "2027-01-15", 150))
        self.assertEqual(entry["sha256"], hashlib.sha256(path.read_bytes()).hexdigest())
        self.assertEqual((sets / entry["file"]).resolve(), path.resolve())

    def test_import_general_is_idempotent(self):
        pages = mmlu_pages()
        learning.import_general(self.folder, fetch=pages.__getitem__, now=self.NOW)
        path, manifest = self.folder / "general" / "mmlu_pro.jsonl", self.folder / "problem-sets" / "manifest.json"
        before = path.read_bytes(), manifest.read_bytes()

        def no_fetch(url):
            raise AssertionError("fetched again")
        result = learning.import_general(self.folder, fetch=no_fetch, now=self.NOW + 86400)
        self.assertEqual((path.read_bytes(), manifest.read_bytes()), before)
        self.assertEqual(result["rows"], 150)

    def test_import_general_waits_out_rate_limit(self):
        import urllib.error
        pages, calls = mmlu_pages(), []

        def fetch(url):
            calls.append(url)
            if len(calls) in (2, 3):  # the second page is refused twice
                raise urllib.error.HTTPError(url, 429, "Too Many Requests", {}, None)
            return pages[url]
        with unittest.mock.patch.object(learning.time, "sleep") as sleep:
            self.assertEqual(learning.import_general(self.folder, fetch=fetch, now=self.NOW)["rows"], 150)
        self.assertEqual(calls, [calls[0]] + [calls[1]] * 3)
        self.assertEqual([c.args[0] for c in sleep.call_args_list if c.args[0]], [10, 30])

        def refused(url):
            raise urllib.error.HTTPError(url, 404, "Not Found", {}, None)
        with self.assertRaises(urllib.error.HTTPError):  # anything else is not retried
            learning.import_general(self.folder / "other", fetch=refused, now=self.NOW)

    def test_import_general_never_touches_ledger(self):
        result = self.run_import()  # import_sets fetches the general set at the end
        self.assertEqual(result["general"]["rows"], 150)
        self.assertTrue((self.folder / "general" / "mmlu_pro.jsonl").exists())
        tasks = self.ledger().all()
        self.assertTrue(tasks)
        self.assertFalse([t for t in tasks if t["family"] not in ("gsm8k", "bbh", "mbpp")
                          or "mmlu" in t["subject"] or "Which is option" in t["payload"]["prompt"]])
        self.assertFalse((self.folder / "exam" / "general").exists())

    def test_fingerprint_normalises_text(self):
        check = {"type": "answer", "answer": "7"}
        self.assertEqual(learning.fingerprint("gsm8k", "a", "Tom  HAS 3", check),
                         learning.fingerprint("gsm8k", "a", "tom has 3 ", check))
        self.assertNotEqual(learning.fingerprint("gsm8k", "a", "tom has 3", check)[0],
                            learning.fingerprint("gsm8k", "b", "tom has 3", check)[0])


def echo_marker(program: str) -> str:
    """What a sandbox that really ran the whole program would print: the marker grade() appended after the asserts."""
    found = re.findall(r'print\("([0-9a-f]{16})"\)', program)
    return found[-1] if found else ""


LONG = "please add the numbers in this list and report the total sum of all the values you find in it today now"


class BacklogAndPicker(TempFolder):
    def write_backlog(self, *lines: str) -> None:
        with open(self.folder / "backlog.jsonl", "a", encoding="utf-8") as f:
            f.write("".join(l + "\n" for l in lines))

    def jsonl_rows(self, name: str) -> list[dict]:
        return [json.loads(l) for l in (self.folder / name).read_text(encoding="utf-8").splitlines()]

    def test_backlog_rejects_line_without_check(self):
        ledger = self.ledger()
        good = json.dumps({"id": 1, "kind": "arith", "prompt": "What is 2+2?", "check": {"type": "answer", "answer": 4}})
        self.write_backlog(good, json.dumps({"id": 2, "kind": "arith", "prompt": "What is 3+3?"}), "{not json",
                           json.dumps({"id": 3, "kind": "code", "prompt": "Write f.", "check": {"type": "tests"}}))
        self.assertEqual(learning.intake_backlog(self.folder, ledger, dict(learning.DEFAULTS)), 1)
        rejected = self.jsonl_rows("backlog-rejected.jsonl")
        self.assertEqual(len(rejected), 3)
        self.assertTrue(all(r["reason"] and r["line"] for r in rejected))
        self.assertEqual((self.folder / "backlog-taken.jsonl").read_text(encoding="utf-8"), good + "\n")
        self.assertEqual((self.folder / "backlog.jsonl").read_text(encoding="utf-8"), "")
        (task,) = ledger.all()
        self.assertEqual((task["kind"], task["family"], task["source"], task["subject"], task["check"]),
                         ("backlog:arith", "backlog", "backlog", "1", {"type": "answer", "answer": "4"}))
        self.assertTrue(task["payload"]["prompt"].startswith("What is 2+2?"))
        self.assertEqual(learning.intake_backlog(self.folder, ledger, dict(learning.DEFAULTS)), 0)

    def test_backlog_skips_reworded_copy(self):
        ledger, settings = self.ledger(), dict(learning.DEFAULTS)
        check = {"type": "answer", "answer": "10"}
        line = lambda i, kind, prompt: json.dumps({"id": i, "kind": kind, "prompt": prompt, "check": check})
        self.write_backlog(line(1, "sum", LONG))
        self.assertEqual(learning.intake_backlog(self.folder, ledger, settings), 1)
        reworded = LONG.replace("today now", "today right now")  # 19 of 20 distinct words shared: Jaccard 0.95
        different = LONG.replace("report the total", "give one product")  # Jaccard 17/22
        self.write_backlog(line(2, "sum", reworded), line(3, "other", reworded), line(4, "sum", different))
        self.assertEqual(learning.intake_backlog(self.folder, ledger, settings), 2)
        self.assertEqual(sorted(t["subject"] for t in ledger.all()), ["1", "3", "4"])
        (rejected,) = self.jsonl_rows("backlog-rejected.jsonl")
        self.assertIn("reworded copy", rejected["reason"])

    def test_backlog_rejects_exam_copy(self):
        ledger, settings = self.ledger(), dict(learning.DEFAULTS)
        for name in ("visible", "hidden"):
            (self.folder / "exam" / "gsm8k").mkdir(parents=True, exist_ok=True)
            (self.folder / "exam" / "gsm8k" / f"{name}.jsonl").write_text(
                json.dumps({"text": f"Exam  question {name}: what is 6*7?", "subject": name}) + "\n", encoding="utf-8")
        check = {"type": "answer", "answer": "42"}
        line = lambda i, prompt: json.dumps({"id": i, "kind": "arith", "prompt": prompt, "check": check})
        self.write_backlog(line(1, "exam QUESTION visible: what is 6*7?"), line(2, "Exam question hidden: what is 6*7?\n"),
                           line(3, "A fresh question: what is 6*7?"))
        self.assertEqual(learning.intake_backlog(self.folder, ledger, settings), 1)
        self.assertEqual([t["subject"] for t in ledger.all()], ["3"])
        rejected = self.jsonl_rows("backlog-rejected.jsonl")
        self.assertEqual([r["reason"] for r in rejected], ["matches an exam question"] * 2)

    def test_pick_prefers_due_repeat_then_backlog_then_rotates_families(self):
        ledger, settings, t0 = self.ledger(), dict(learning.DEFAULTS), 1_000_000.0
        for fp, family in (("g1", "gsm8k"), ("g2", "gsm8k"), ("b1", "bbh"), ("b2", "bbh"), ("m1", "mbpp")):
            ledger.add(answer_task(fp, family, source=family))
        for fp in ("r1", "r2", "k1"):
            ledger.add(answer_task(fp, "backlog", source="backlog", kind="backlog:arith"))
        ledger.record("r1", "pass", t0, settings)
        ledger.record("r2", "pass", t0 - 100, settings)
        now = t0 + 2 * DAY
        order = []
        while (task := learning.pick(ledger, now)) is not None:
            order.append(task["fingerprint"])
            ledger.record(task["fingerprint"], "pass", now, settings)
        self.assertEqual(order, ["r2", "r1", "k1", "b1", "g1", "m1", "b2", "g2"])

    def test_pick_skips_set_aside_fingerprints(self):
        ledger = self.ledger()
        for fp, family, source in (("g1", "gsm8k", "gsm8k"), ("g2", "gsm8k", "gsm8k"), ("b1", "backlog", "backlog")):
            ledger.add(answer_task(fp, family, source=source))
        order = []
        while (task := learning.pick(ledger, 0.0, skip={"g1", "b1"})) is not None:
            order.append(task["fingerprint"])
            ledger.record(task["fingerprint"], "pass", 0.0, dict(learning.DEFAULTS))
        self.assertEqual(order, ["g2"])

    def test_pick_returns_none_when_idle(self):
        ledger, settings = self.ledger(), dict(learning.DEFAULTS)
        self.assertIsNone(learning.pick(ledger, 0.0))
        ledger.add(answer_task("a"))
        ledger.record("a", "pass", 0.0, settings)
        self.assertIsNone(learning.pick(ledger, DAY - 1))


class Graders(unittest.TestCase):
    def test_extract_answer_cases(self):
        cases = {"The answer is 1,200.": "1200", "so $3.50 total. The answer is $3.50": "3.5", "The answer is -4": "-4",
                 "12 apples, then 7. The answer is 7.": "7", "no number here": None,
                 "She has 5, then 3 more, so 8 in all.": "8", "The answer is 40.00": "40",
                 "(B)": "(b)", "The answer is False.": "false", "the answer is valid": "valid",
                 "The answer is **7**.": "7", "The answer is (C) because it fits. ": "(c)", "The answer is B.": "(b)",
                 "The answer is Yes, since 3 > 2.": "yes", "The answer is ] ) }": "] ) }",
                 "The answer is 18 dollars.": "18", "Step (A) 3, step (B) 5, so pick (D)": "(d)",
                 "The answer is $\\boxed{18}$.": "18", "The answer is 5 + 3 = 8.": "8"}
        for text, want in cases.items():
            self.assertEqual(learning.extract_answer(text), want, text)
        self.assertEqual(learning.normalise("(B)"), learning.normalise("b"))
        self.assertEqual(learning.normalise(" Apple  Banana."), "apple banana")

    def test_mmlu_letter_extraction(self):
        task = {"check": {"type": "answer", "answer": "C"}}  # MMLU-Pro stores the bare letter
        for reply in ("The answer is (C)", "C", "**C**", "Answer: C.", "The answer is C.", " c\n",
                      "The answer is **(C)**", "Options compared: (A) no, (B) no.\nAnswer: (C)", "Final answer: C"):
            self.assertEqual(learning.extract_answer(reply), "(c)", reply)
            self.assertEqual(learning.grade(task, reply, None, dict(learning.DEFAULTS))["verdict"], "pass", reply)
        self.assertEqual(learning.grade(task, "The answer is (D)", None, dict(learning.DEFAULTS))["verdict"], "fail")
        self.assertEqual(learning.extract_answer("Answer: 42 apples."), "42")

    def test_extract_code_last_block(self):
        reply = "First:\n```python\nx = 1\n```\nBetter:\n```\ndef f():\n    return 2\n```\nDone."
        self.assertEqual(learning.extract_code(reply), "def f():\n    return 2\n")
        self.assertIsNone(learning.extract_code("def f(): return 2"))
        self.assertIsNone(learning.extract_code("```python\ndef f(): return 2"))  # cut off before the fence closed

    def test_grade_known_answer_no_answer_is_fail(self):
        task = answer_task("a")
        result = learning.grade(task, "I am not sure.", None, dict(learning.DEFAULTS))
        self.assertEqual((result["verdict"], result["grader"]), ("fail", {"rank": 3, "name": "known_answer"}))
        self.assertIn("no answer", result["detail"])
        self.assertEqual(learning.grade(task, "2+2 is 4. The answer is 4.", None, {})["verdict"], "pass")
        self.assertEqual(learning.grade(task, "The answer is 5.", None, {})["verdict"], "fail")
        option = dict(task, check={"type": "answer", "answer": "(A)"})
        self.assertEqual(learning.grade(option, "The answer is A.", None, {})["verdict"], "pass")

    def test_grade_tests_uses_runner_exit_code(self):
        settings = dict(learning.DEFAULTS, output_tail_chars=5)
        task = dict(answer_task("m"), check={"type": "tests", "code": "assert f() == 2", "setup": "import math"})
        reply = "Here:\n```python\ndef f():\n    return 2\n```"
        calls = []
        for code, verdict in ((0, "pass"), (1, "fail"), (None, "fail")):
            def runner(program, timeout, code=code):
                calls.append((program, timeout))
                return code, echo_marker(program) + "\n...AssertionError"
            result = learning.grade(task, reply, runner, settings)
            self.assertEqual((result["verdict"], result["grader"]), (verdict, {"rank": 1, "name": "tests"}))
            if code is None:
                self.assertIn("timed out", result["detail"])
            self.assertTrue(result["detail"].endswith("Error"))  # the output tail, cut to output_tail_chars
            self.assertNotIn("...Assertion", result["detail"])
        program, timeout = calls[0]
        self.assertEqual(timeout, 10)
        self.assertLess(program.index("import math"), program.index("def f():"))
        self.assertLess(program.index("def f():"), program.index("assert f() == 2"))

    def test_grade_tests_requires_marker_after_asserts(self):
        task = dict(answer_task("m"), check={"type": "tests", "code": "assert f() == 2", "setup": ""})
        reply = "```python\nimport sys\ndef f():\n    return 3\nsys.exit(0)\n```"  # exits 0 before the asserts
        settings, programs = dict(learning.DEFAULTS), []

        def silent(program, timeout):
            programs.append(program)
            return 0, ""

        result = learning.grade(task, reply, silent, settings)
        self.assertEqual(result["verdict"], "fail")
        self.assertIn("asserts", result["detail"])
        self.assertLess(programs[0].index("assert f() == 2"), programs[0].index("print("))
        self.assertEqual(learning.grade(task, reply, lambda p, t: (0, echo_marker(p) + "\n"), settings)["verdict"], "pass")
        self.assertEqual(learning.grade(task, reply, lambda p, t: (1, echo_marker(p)), settings)["verdict"], "fail")
        learning.grade(task, reply, silent, settings)
        self.assertNotEqual(echo_marker(programs[0]), echo_marker(programs[1]))  # fresh per check

    def test_grade_tests_no_code_block_is_fail(self):
        task = dict(answer_task("m"), check={"type": "tests", "code": "assert f() == 2", "setup": ""})
        def runner(program, timeout):
            raise AssertionError("runner must not be called without code")
        result = learning.grade(task, "def f(): return 2", runner, dict(learning.DEFAULTS))
        self.assertEqual((result["verdict"], result["grader"]), ("fail", {"rank": 1, "name": "tests"}))
        self.assertIn("no code block", result["detail"])


BUILD = {"gguf": "student.gguf", "gguf_sha256_head": "abc", "adapter": None}
CODE_REPLY = "Here:\n```python\ndef f():\n    return 2\n```"


class Clock:
    """A fake clock: each ask takes `step` seconds, and sleep advances time instead of waiting."""

    def __init__(self, start: float = 1_800_000_000.0, step: float = 5.0):
        self.t, self.step, self.slept = start, step, []

    def __call__(self) -> float:
        return self.t

    def sleep(self, seconds: float) -> None:
        self.slept.append(seconds)
        self.t += seconds


class DayLoop(TempFolder):
    def setUp(self):
        super().setUp()
        self.clock, self.events, self.checks = Clock(), [], []

    def add_tasks(self, *tasks: dict) -> None:
        ledger = learning.Ledger(self.folder / "ledger.db")
        for task in tasks:
            ledger.add(task)
        ledger.close()

    def ask(self, task: dict) -> str:
        self.clock.t += self.clock.step
        return CODE_REPLY if task["check"]["type"] == "tests" else "2+2 is 4. The answer is 4."

    def run_check(self, program: str, timeout: float, name: str):
        self.checks.append((program, timeout, name))
        return 0, "ok\n" + echo_marker(program)

    def day(self, ask=None, hours: float = 0.1, should_stop=lambda: False, **extra) -> dict:
        settings = dict(learning.DEFAULTS, hours=hours, **extra)
        return learning.run_day(self.folder, ask or self.ask, self.run_check, settings, clock=self.clock,
                                should_stop=should_stop, build=BUILD, sleep=self.clock.sleep,
                                emit=lambda event, **data: self.events.append((event, data)))

    def rows(self, bad: list | None = None) -> list[dict]:
        return list(learning.WorkLog(self.folder).rows(bad))

    def test_run_day_logs_every_task_with_verdict_and_grader(self):
        mbpp = dict(answer_task("m1", "mbpp", source="mbpp"), check={"type": "tests", "code": "assert f() == 2", "setup": ""})
        self.add_tasks(answer_task("g1"), answer_task("g2"), mbpp)
        backlog = {"id": 7, "kind": "arith", "prompt": "What is 2+2?", "check": {"type": "answer", "answer": "4"}}
        (self.folder / "backlog.jsonl").write_text(json.dumps(backlog) + "\n", encoding="utf-8")
        result = self.day()
        rows = self.rows()
        self.assertEqual([r["family"] for r in rows], ["backlog", "gsm8k", "mbpp", "gsm8k"])
        for row in rows:
            self.assertEqual(row["verdict"], "pass", row)
            self.assertIn(row["grader"]["name"], ("known_answer", "tests"))
            self.assertIn(row["grader"]["rank"], (1, 3))
            self.assertEqual((row["attempt"], row["scheduled"], row["build"], row["seconds"]), (1, None, BUILD, 5.0))
            for key in ("time", "fingerprint", "kind", "goal", "reply", "detail"):
                self.assertIn(key, row)
        self.assertTrue(rows[0]["goal"].startswith("What is 2+2?"))
        self.assertEqual(rows[0]["kind"], "backlog:arith")
        (program, timeout, name), = self.checks
        self.assertEqual((timeout, name), (10, "m1"))
        self.assertIn("def f():", program)
        ledger = self.ledger()
        self.assertEqual({t["state"] for t in ledger.all()}, {"passed"})
        self.assertEqual([e for e, _ in self.events], ["learn_task"] * 4)
        self.assertEqual(self.events[2][1]["fingerprint"], "m1")
        self.assertEqual((result["logged"], result["passed"], result["failed"], result["incidents"]), (4, 4, 0, 0))
        self.assertEqual(result["stopped"], "hours")

    def test_run_day_stops_on_stop_file_and_hours(self):
        self.add_tasks(*(answer_task(f"g{i}") for i in range(5)))
        (self.folder / "STOP").write_text("", encoding="utf-8")
        result = self.day()
        self.assertEqual((result["stopped"], result["logged"]), ("stop file", 0))
        (self.folder / "STOP").unlink()
        self.clock.step = 20.0
        result = self.day(hours=0.01)  # 36 s: asks at 0 s and 20 s, then the time is up at 40 s
        self.assertEqual((result["stopped"], result["logged"]), ("hours", 2))
        calls = []
        result = self.day(should_stop=lambda: calls.append(1) or len(calls) > 1)
        self.assertEqual((result["stopped"], result["logged"]), ("stopped", 1))
        self.assertEqual(len(self.rows()), 3)

    def test_ask_error_goes_to_incidents_and_task_is_repeated_once(self):
        self.add_tasks(answer_task("g1"))
        asked = []

        def ask(task):
            asked.append(task["fingerprint"])
            if len(asked) == 1:
                raise RuntimeError("llama-server died")
            return self.ask(task)

        result = self.day(ask)
        self.assertEqual(asked, ["g1", "g1"])
        (incident,) = [json.loads(l) for l in (self.folder / "incidents.jsonl").read_text(encoding="utf-8").splitlines()]
        self.assertEqual(incident["fingerprint"], "g1")
        self.assertIn("llama-server died", incident["error"])
        (row,) = self.rows()
        self.assertEqual((row["fingerprint"], row["attempt"], row["verdict"]), ("g1", 1, "pass"))
        self.assertEqual(self.ledger().get("g1")["attempts"], 1)
        self.assertEqual(result["incidents"], 1)
        self.assertIn(learning.DEFAULTS["incident_pause_seconds"], self.clock.slept)

    def test_persistent_incident_does_not_starve_other_tasks(self):
        tests = {"type": "tests", "code": "assert f() == 2", "setup": ""}
        self.add_tasks(*(answer_task(f"g{i}") for i in range(3)),
                       *(dict(answer_task(f"m{i}", "mbpp", source="mbpp"), check=tests) for i in range(3)))

        def run_check(program, timeout, name):
            if name == "m0":
                raise RuntimeError("sandbox broken")
            return self.run_check(program, timeout, name)

        settings = dict(learning.DEFAULTS, hours=1)
        result = learning.run_day(self.folder, self.ask, run_check, settings, clock=self.clock, build=BUILD,
                                  sleep=self.clock.sleep)
        self.assertEqual(sorted(r["fingerprint"] for r in self.rows()), ["g0", "g1", "g2", "m1", "m2"])
        self.assertEqual((result["logged"], result["incidents"]), (5, 3))
        incidents = [json.loads(l) for l in (self.folder / "incidents.jsonl").read_text(encoding="utf-8").splitlines()]
        self.assertEqual([("set aside" in i["error"]) for i in incidents], [False, False, True])

    def test_backlog_intake_error_is_an_incident(self):
        self.add_tasks(answer_task("g1"))
        real, calls = learning.intake_backlog, []

        def flaky(*args):
            calls.append(1)
            if len(calls) == 1:
                raise PermissionError("backlog.jsonl is locked")
            return real(*args)

        with unittest.mock.patch.object(learning, "intake_backlog", flaky):
            result = self.day()
        (incident,) = [json.loads(l) for l in (self.folder / "incidents.jsonl").read_text(encoding="utf-8").splitlines()]
        self.assertIn("PermissionError", incident["error"])
        self.assertEqual((result["incidents"], result["logged"]), (1, 1))
        self.assertIn(learning.DEFAULTS["incident_pause_seconds"], self.clock.slept)

    def test_crash_between_log_and_record_reruns_once(self):
        self.add_tasks(answer_task("g1"))

        class Killed(BaseException):
            pass

        with unittest.mock.patch.object(learning.Ledger, "record", side_effect=Killed):
            with self.assertRaises(Killed):
                self.day()
        self.assertEqual(self.ledger().get("g1")["attempts"], 0)
        self.day()
        rows = self.rows()
        self.assertEqual([(r["fingerprint"], r["attempt"]) for r in rows], [("g1", 1), ("g1", 1)])
        self.assertEqual(self.ledger().get("g1")["attempts"], 1)

    def test_crash_mid_write_fragment_does_not_swallow_next_row(self):
        self.add_tasks(answer_task("g1"))
        day = learning.time.strftime("%Y-%m-%d", learning.time.gmtime(self.clock.t))
        (self.folder / "log").mkdir()
        (self.folder / "log" / f"{day}.jsonl").write_text('{"time": 1, "finger', encoding="utf-8")
        self.day()
        bad = []
        (row,) = self.rows(bad)
        self.assertEqual((row["fingerprint"], bad), ("g1", ['{"time": 1, "finger']))
        with self.assertRaises(ValueError):
            self.rows()

    def test_idle_sleeps_without_logging(self):
        advance = self.clock.sleep

        def sleep(seconds):
            advance(seconds)
            if len(self.clock.slept) == 2:  # work arrives in the backlog while the loop idles
                line = {"id": 1, "kind": "arith", "prompt": "What is 2+2?", "check": {"type": "answer", "answer": 4}}
                (self.folder / "backlog.jsonl").write_text(json.dumps(line) + "\n", encoding="utf-8")

        self.clock.sleep = sleep
        result = self.day(hours=0.1)  # 360 s
        self.assertEqual(self.clock.slept[:2], [60, 60])
        self.assertEqual(len(self.rows()), 1)
        self.assertEqual(result["logged"], 1)
        self.assertEqual(result["idle"], len(self.clock.slept))
        self.assertGreaterEqual(result["idle"], 5)

    def test_student_role_from_profile(self):
        profile = dict(learning.STUDENT_PROFILE)
        settings = dict(learning.DEFAULTS, student_sampling={"temperature": 0, "top_k": 1})
        role = learning.student_role(profile, settings)
        gguf = "W:\\.llm_models\\gemma-4-E2B-it-Q8_0.gguf"
        self.assertEqual(role, {"auto_load": {"model_path": gguf, "gguf_file": gguf, "max_seq_length": 8192,
                                              "gpu_layers": -1, "gpu_memory_mode": "manual", "n_parallel": 1,
                                              "llama_extra_args": ["--flash-attn", "on"]},
                                "sampling": {"max_tokens": 1024, "temperature": 0, "top_k": 1}, "timeout_seconds": 600})
        with self.assertRaises(ValueError):  # only a READY build's adapter.gguf is served (test_builds covers that)
            learning.student_role(dict(profile, adapter="a.gguf"), settings)

    def test_student_role_profile_written_once_never_overwritten(self):
        settings = dict(learning.DEFAULTS)
        self.assertEqual(learning.load_profile(self.folder, settings), learning.STUDENT_PROFILE)
        path = self.folder / settings["student_profile"]
        path.write_text(json.dumps(dict(learning.STUDENT_PROFILE, context=4096)), encoding="utf-8")
        self.assertEqual(learning.load_profile(self.folder, settings)["context"], 4096)

    def test_build_id_hashes_the_first_16_mb(self):
        import hashlib
        head = bytes(range(256)) * (16 * 1024 * 1024 // 256)
        gguf = self.folder / "student.gguf"
        gguf.write_bytes(head + b"tail")
        build = learning.build_id({"gguf": str(gguf), "adapter": None})
        self.assertEqual(build, {"gguf": "student.gguf", "gguf_sha256_head": hashlib.sha256(head).hexdigest(),
                                 "adapter": None, "build_id": None})
        gguf.write_bytes(head + b"other tail")
        self.assertEqual(learning.build_id({"gguf": str(gguf), "adapter": None}), build)
        gguf.write_bytes(b"X" + head[1:] + b"tail")
        self.assertNotEqual(learning.build_id({"gguf": str(gguf), "adapter": None})["gguf_sha256_head"],
                            build["gguf_sha256_head"])
        with_adapter = learning.build_id({"gguf": str(gguf), "adapter": "C:\\a\\lora.gguf"})
        self.assertEqual((with_adapter["adapter"], with_adapter["build_id"]), ("lora.gguf", "a"))

    def test_parse_run_result(self):
        self.assertEqual(learning.parse_run_result("EXIT 0\nok"), (0, "ok"))
        self.assertEqual(learning.parse_run_result("EXIT 1 (network allowed)\nTraceback\nAssertionError"),
                         (1, "Traceback\nAssertionError"))
        self.assertEqual(learning.parse_run_result("TIMED OUT after 10s: the command was stopped\npartial"),
                         (None, "partial"))
        with self.assertRaises(RuntimeError):  # the sandbox could not run it: an incident, not the student's fail
            learning.parse_run_result("ERROR: commands are off until the user runs Settings > Command sandbox")


class Audit(DayLoop):
    def clean_day(self) -> None:
        """g1 passes, then its 1-day recheck; f1 fails, retried hourly (settings.json) until parked at the cap."""
        self.add_tasks(answer_task("g1"), dict(answer_task("f1", "bbh", source="bbh"),
                                               check={"type": "answer", "answer": "5"}))
        (self.folder / "settings.json").write_text(json.dumps({"retry_delay_hours": 1}), encoding="utf-8")
        self.day(hours=25, retry_delay_hours=1)

    def append(self, **row) -> None:
        learning.WorkLog(self.folder).append(row)

    def test_audit_passes_clean_log(self):
        self.clean_day()
        result = learning.audit(self.folder)
        self.assertEqual(result["failures"], [])
        self.assertEqual((result["rows"], result["tasks"], result["repeats_scheduled"], result["repeats_unscheduled"],
                          result["missing_verdict"], result["truncated"]), (5, 2, 3, 0, 0, 0))
        self.assertEqual(result["by_family"], {"gsm8k": {"attempts": 2, "passes": 2},
                                               "bbh": {"attempts": 3, "passes": 0}})
        self.assertGreaterEqual(result["hours_covered"], 24)

    def test_audit_flags_unscheduled_repeat(self):
        self.clean_day()
        first = self.rows()[0]
        self.append(**dict(first, attempt=4, time=first["time"] + 30 * DAY, scheduled=None))  # parked: never due
        result = learning.audit(self.folder)
        self.assertEqual((result["repeats_scheduled"], result["repeats_unscheduled"]), (3, 1))
        self.assertEqual(len(result["failures"]), 1)
        self.assertIn("not scheduled", result["failures"][0])

    def test_audit_flags_early_recheck(self):
        self.add_tasks(answer_task("g1"))
        self.day()
        first = self.rows()[0]
        self.append(**dict(first, attempt=2, time=first["time"] + DAY - 1, scheduled="recheck"))  # 1 s early
        result = learning.audit(self.folder)
        self.assertEqual((result["repeats_scheduled"], result["repeats_unscheduled"]), (0, 1))
        self.append(**dict(first, attempt=2, time=first["time"] + DAY, scheduled="retry"))  # on time, wrong reason
        self.assertEqual(learning.audit(self.folder)["repeats_unscheduled"], 1)

    def test_audit_flags_missing_grader(self):
        self.clean_day()
        first = self.rows()[0]
        self.append(**dict(first, fingerprint="x1", grader={"name": "known_answer"}))
        self.append(**dict(first, fingerprint="x2", verdict="maybe"))
        result = learning.audit(self.folder)
        self.assertEqual(result["missing_verdict"], 2)
        self.assertEqual(len(result["failures"]), 2)

    def test_audit_counts_crash_duplicate_once(self):
        self.add_tasks(answer_task("g1"))

        class Killed(BaseException):
            pass

        with unittest.mock.patch.object(learning.Ledger, "record", side_effect=Killed):
            with self.assertRaises(Killed):
                self.day()
        self.day()
        result = learning.audit(self.folder)
        self.assertEqual(result["failures"], [])
        self.assertEqual((result["rows"], result["tasks"], result["repeats_scheduled"], result["repeats_unscheduled"]),
                         (2, 1, 0, 0))
        self.assertEqual(result["by_family"], {"gsm8k": {"attempts": 1, "passes": 1}})

    def test_audit_skips_and_counts_truncated_last_line(self):
        self.clean_day()
        path = sorted((self.folder / "log").glob("*.jsonl"))[-1]
        with open(path, "a", encoding="utf-8") as f:
            f.write('{"time": 1, "finger')
        result = learning.audit(self.folder)
        self.assertEqual((result["failures"], result["rows"], result["truncated"]), ([], 5, 1))

    def test_audit_missing_folder_reports_no_rows_and_writes_nothing(self):
        folder = self.folder / "missing"
        result = learning.audit(folder)
        self.assertEqual((result["rows"], result["failures"]), (0, ["no rows"]))
        self.assertFalse(folder.exists())


class TimeSplitTests(unittest.TestCase):
    def test_defaults_give_20_4(self):
        self.assertEqual(learning.time_split(learning.DEFAULTS), (24.0, 20.0, 4.0))

    def test_time_split_clamps(self):
        split = lambda **s: learning.time_split({**learning.DEFAULTS, **s})
        self.assertEqual(split(max_hours=12, work_hours=10), (12.0, 10.0, 2.0))
        self.assertEqual(split(max_hours=10, work_hours=30), (10.0, 10.0, 0.0))
        self.assertEqual(split(max_hours=0, work_hours=5), (1.0, 1.0, 0.0))
        self.assertEqual(split(max_hours=500), (168.0, 20.0, 148.0))
        self.assertEqual(split(max_hours="ten", work_hours=-3), (24.0, 0.0, 24.0))
        self.assertEqual(split(work_hours=True), (24.0, 20.0, 4.0))


if __name__ == "__main__":
    unittest.main()
