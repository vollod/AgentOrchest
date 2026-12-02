"""Tests for sleep.py (self-learning phase 3): the sorter, the example set and the dataset builder. Temp folders only."""
import json
import random
import tempfile
import unittest
import unittest.mock
from pathlib import Path

import learning
import sleep

T = 1_000_000.0
KNOWN = {"rank": 3, "name": "known_answer"}
TESTS = {"rank": 1, "name": "tests"}


def log_row(fp: str, verdict: str, t: float, reply: str = "The answer is 4.", family: str = "gsm8k",
            grader: dict = KNOWN, goal: str | None = None) -> dict:
    return {"time": t, "fingerprint": fp, "family": family, "kind": family, "attempt": 1, "scheduled": None,
            "build": None, "goal": goal or f"Question {fp}?", "reply": reply, "verdict": verdict, "grader": grader,
            "detail": "", "seconds": 1.0}


def task(fp: str, family: str = "gsm8k", subject: str | None = None, prompt: str | None = None) -> dict:
    return {"fingerprint": fp, "kind": family, "family": family, "subject": subject or fp, "input_version": "v",
            "source": family, "payload": {"prompt": prompt or f"Question {fp}?", "text": prompt or f"Question {fp}?"},
            "check": {"type": "answer", "answer": "4"}}


def read_jsonl(path: Path) -> list[dict]:
    return [json.loads(l) for l in path.read_text(encoding="utf-8").splitlines() if l.strip()] if path.exists() else []


class TempFolder(unittest.TestCase):
    def setUp(self):
        self._tmp = tempfile.TemporaryDirectory()
        self.folder = Path(self._tmp.name)
        self.addCleanup(self._tmp.cleanup)
        self.settings = dict(learning.DEFAULTS)

    def ledger(self) -> "learning.Ledger":
        ledger = learning.Ledger(self.folder / "ledger.db")
        self.addCleanup(ledger.close)
        return ledger

    def examples(self) -> "sleep.Examples":
        examples = sleep.Examples(self.folder)
        self.addCleanup(examples.close)
        return examples

    def log(self, *rows: dict) -> None:
        log = learning.WorkLog(self.folder)
        for row in rows:
            log.append(row)

    def build(self, night: int, seed: int = 0):
        train, heldout, stats = sleep.build_dataset(self.folder, night, self.settings, random.Random(seed))
        return read_jsonl(train), read_jsonl(heldout), stats


class Sorter(TempFolder):
    def test_sort_piles(self):
        ledger = self.ledger()
        ledger.add(task("parked"))
        for i in range(3):
            ledger.record("parked", "fail", T + i, self.settings)
        self.log(log_row("old", "pass", T - 10),  # before the window: not sorted
                 log_row("a", "pass", T + 1),
                 log_row("m", "pass", T + 2, reply="```python\ndef f():\n    return 1\n```", family="mbpp", grader=TESTS),
                 log_row("b", "fail", T + 3, reply="The answer is 5."),
                 log_row("j", "pass", T + 4, grader={"rank": 2, "name": "judge"}))
        piles = sleep.sort_log(self.folder, T, 1)
        self.assertEqual(piles, {"verified": 2, "examples_added": 2, "skill_notes": 0, "parked": 1, "left_in_log": 2,
                                 "exam_skipped": 0})
        examples = self.examples()
        self.assertEqual(sorted(e["fingerprint"] for e in examples.new_since(1)), ["a", "m"])
        self.assertEqual([r["fingerprint"] for r in read_jsonl(self.folder / "parked.jsonl")], ["parked"])
        self.assertEqual(read_jsonl(self.folder / "skill_notes.jsonl"), [])

    def test_failed_then_fixed_is_a_skill_note(self):
        self.log(log_row("z", "fail", T - 100, reply="The answer is 1."),  # failed before the window, fixed inside it
                 log_row("x", "fail", T + 1, reply="The answer is 5."),
                 log_row("x", "pass", T + 2, reply="The answer is 4."),
                 log_row("y", "pass", T + 3),
                 log_row("y", "fail", T + 4, reply="The answer is 7."),  # passed then failed: no note
                 log_row("z", "pass", T + 5))
        piles = sleep.sort_log(self.folder, T, 1)
        self.assertEqual(piles["skill_notes"], 2)
        notes = {n["fingerprint"]: n for n in read_jsonl(self.folder / "skill_notes.jsonl")}
        self.assertEqual(notes["x"], {"fingerprint": "x", "family": "gsm8k", "prompt": "Question x?",
                                      "failing_reply": "The answer is 5.", "passing_reply": "The answer is 4.",
                                      "time": T + 2})
        self.assertEqual(notes["z"]["failing_reply"], "The answer is 1.")
        self.assertNotIn("y", notes)

    def test_parked_goes_to_parked_list(self):
        ledger = self.ledger()
        ledger.add(task("p", family="bbh", subject="snarks/1"))
        ledger.add(task("q"))
        for i in range(3):
            ledger.record("p", "fail", T + i, self.settings)
        ledger.record("q", "fail", T, self.settings)  # failed once: retried, not parked
        sleep.sort_log(self.folder, T, 1)
        self.assertEqual(read_jsonl(self.folder / "parked.jsonl"),
                         [{"fingerprint": "p", "family": "bbh", "prompt": "Question p?",
                           "check": {"type": "answer", "answer": "4"}, "attempts": 3}])

    def test_sort_is_idempotent(self):
        ledger = self.ledger()
        ledger.add(task("p"))
        for i in range(3):
            ledger.record("p", "fail", T + i, self.settings)
        self.log(log_row("x", "fail", T + 1, reply="no"), log_row("x", "pass", T + 2), log_row("a", "pass", T + 3))
        first = sleep.sort_log(self.folder, T, 1)
        files = {name: (self.folder / name).read_bytes() for name in ("skill_notes.jsonl", "parked.jsonl")}
        examples = self.examples()
        version = examples.version()
        second = sleep.sort_log(self.folder, T, 1)
        self.assertEqual((first["examples_added"], first["skill_notes"], first["parked"]), (2, 1, 1))
        self.assertEqual((second["examples_added"], second["skill_notes"], second["parked"]), (0, 0, 0))
        self.assertEqual({name: (self.folder / name).read_bytes() for name in files}, files)
        self.assertEqual(examples.version(), version)

    def test_code_reply_trimmed_to_passing_block(self):
        code_reply = "Sure, here it is:\n```py\ndef f(x):\n    return x + 1\n```\nIt adds one. Hope this helps!"
        self.log(log_row("m", "pass", T + 1, reply=code_reply, family="mbpp", grader=TESTS),
                 log_row("a", "pass", T + 2, reply="Two plus two.\nThe answer is 4."))
        sleep.sort_log(self.folder, T, 1)
        replies = {e["fingerprint"]: e["reply"] for e in self.examples().new_since(1)}
        self.assertEqual(replies["m"], "```python\ndef f(x):\n    return x + 1\n```")
        self.assertEqual(replies["a"], "Two plus two.\nThe answer is 4.")  # known-answer replies are kept as given


class ExampleSet(TempFolder):
    def test_add_dedupes_and_flags_first_night_as_anchors(self):
        examples = self.examples()
        self.assertTrue(examples.add("a", "gsm8k", "Q a", "R", "known_answer", "student", 2))
        version = examples.version()
        self.assertFalse(examples.add("a", "gsm8k", "Q a", "R", "known_answer", "student", 3))
        self.assertEqual(examples.version(), version)  # a duplicate changes nothing
        self.assertTrue(examples.add("b", "gsm8k", "Q b", "R", "known_answer", "student", 3))
        self.assertGreater(examples.version(), version)
        self.assertEqual([e["fingerprint"] for e in examples.anchors()], ["a"])
        self.assertEqual([e["fingerprint"] for e in examples.older(3)], ["a"])
        self.assertEqual([e["fingerprint"] for e in examples.new_since(3)], ["b"])


class Dataset(TempFolder):
    def add(self, examples, fp, family, night, prompt=None):
        examples.add(fp, family, prompt or f"Question {fp}?", f"The answer is {fp}.", "known_answer", "student", night)

    def test_dataset_messages_format(self):
        self.settings["heldout_fraction"] = 0
        examples = self.examples()
        self.add(examples, "a", "gsm8k", 1)
        train, heldout, stats = self.build(1)
        self.assertEqual(train, [{"messages": [{"role": "user", "content": "Question a?"},
                                               {"role": "assistant", "content": "The answer is a."}],
                                  "family": "gsm8k", "fingerprint": "a"}])
        self.assertEqual(heldout, [])
        self.assertTrue((self.folder / "nights" / "1" / "train.jsonl").exists())
        self.assertTrue((self.folder / "nights" / "1" / "heldout.jsonl").exists())

    def test_dataset_mix_cap_and_heldout(self):
        self.settings.update(train_cap=40, heldout_fraction=0.1, replay_fraction=0.3, anchor_fraction=0.1)
        examples = self.examples()
        for i in range(20):
            self.add(examples, f"n1-{i}", "gsm8k", 1)  # the first night: anchors
            self.add(examples, f"n2-{i}", "gsm8k", 2)  # an earlier night: replay
        for family, count in (("gsm8k", 50), ("backlog", 5), ("mbpp", 30)):
            for i in range(count):
                self.add(examples, f"{family}-{i}", family, 3)
        train, heldout, stats = self.build(3)
        new = [r for r in train + heldout if not r["fingerprint"].startswith(("n1-", "n2-"))]
        self.assertEqual(len(new), 40)  # the cap
        by_family = {f: sum(r["family"] == f for r in new) for f in ("gsm8k", "backlog", "mbpp")}
        self.assertEqual(by_family["backlog"], 5)
        self.assertLessEqual(abs(by_family["gsm8k"] - by_family["mbpp"]), 1)  # evenly across families
        self.assertEqual(len(heldout), 4)
        self.assertTrue(all(r in new for r in heldout))  # only new examples are held out
        self.assertEqual(sum(r["fingerprint"].startswith("n2-") for r in train), 12)  # replay 0.3 x 40
        self.assertEqual(sum(r["fingerprint"].startswith("n1-") for r in train), 4)  # anchors 0.1 x 40
        self.assertEqual(len(train), 36 + 12 + 4)
        self.assertEqual({r["fingerprint"] for r in train} & {r["fingerprint"] for r in heldout}, set())
        self.assertEqual(len({r["fingerprint"] for r in train}), len(train))  # deduped
        self.assertEqual((stats["new"], stats["train"], stats["heldout"], stats["replay"], stats["anchors"]),
                         (40, 52, 4, 12, 4))

    def test_exam_items_never_in_dataset(self):
        """An exam item in the example set (either half, any family, by fingerprint or by normalised prompt) makes the
        builder refuse the whole night with ValueError; nothing is written."""
        gsm = {"subject": "test/0", "text": "How many apples?", "check": {"type": "answer", "answer": "3"},
               "family": "gsm8k"}
        gsm["prompt"] = learning.student_prompt(gsm["text"], gsm["check"])
        mbpp = {"subject": "11", "text": "Write f.", "check": {"type": "tests", "code": "assert f()", "setup": ""},
                "family": "mbpp"}
        mbpp["prompt"] = learning.student_prompt(mbpp["text"], mbpp["check"])
        learning._write_jsonl(self.folder / "exam" / "gsm8k" / "hidden.jsonl", [gsm])
        learning._write_jsonl(self.folder / "exam" / "mbpp" / "visible.jsonl", [mbpp])
        mbpp_fp = learning.fingerprint("mbpp", mbpp["subject"], mbpp["text"], mbpp["check"])[0]
        smuggled = [("hidden half, prompt re-spaced and re-cased", "s1", "gsm8k", "  " + gsm["prompt"].upper() + " "),
                    ("hidden half, bare text", "s2", "backlog", "how many   APPLES?"),
                    ("visible half, fingerprint", mbpp_fp, "mbpp", "Some other wording")]
        examples = self.examples()
        for night, (case, fp, family, prompt) in enumerate(smuggled, start=1):
            with self.subTest(case):
                self.add(examples, f"clean{night}", "gsm8k", night)
                self.add(examples, fp, family, night, prompt=prompt)
                with self.assertRaises(ValueError):
                    self.build(night)
                self.assertFalse((self.folder / "nights" / str(night) / "train.jsonl").exists())
                examples.db.execute("DELETE FROM examples WHERE fingerprint = ?", (fp,))
                examples.db.commit()

    def test_general_tasks_never_in_dataset(self):
        self.settings["heldout_fraction"] = 0.5
        ledger = self.ledger()
        ledger.add(task("gen", family="bbh", subject="navigate/3", prompt="Walk two steps."))
        ledger.add(task("gen2", family="bbh", subject="snarks/0", prompt="Which is sarcastic?"))
        ledger.add(task("ok", family="bbh", subject="boolean_expressions/1", prompt="not True is"))
        examples = self.examples()
        self.add(examples, "gen", "bbh", 1, prompt="Walk two steps.")
        self.add(examples, "gen2", "bbh", 1, prompt="Which is sarcastic?")
        self.add(examples, "copy", "backlog", 1, prompt="walk TWO steps.")  # a general item's text under another name
        self.add(examples, "ok", "bbh", 1, prompt="not True is")
        self.add(examples, "g", "gsm8k", 1)
        train, heldout, stats = self.build(1)
        written = {r["fingerprint"] for r in train + heldout}
        self.assertEqual(written, {"ok", "g"})
        self.assertEqual(stats["excluded_general"], 3)

    def test_mmlu_general_frees_bbh_tasks_and_keeps_its_own_text_out(self):
        self.settings["heldout_fraction"] = 0.5
        (self.folder / "general").mkdir()
        (self.folder / "general" / "mmlu_pro.jsonl").write_text(
            json.dumps({"subject": "mmlu_pro/1", "text": "What is the noise figure?"}) + "\n", encoding="utf-8")
        ledger = self.ledger()
        ledger.add(task("gen", family="bbh", subject="navigate/3", prompt="Walk two steps."))
        examples = self.examples()
        self.add(examples, "gen", "bbh", 1, prompt="Walk two steps.")  # the BBH fallback tasks now train
        self.add(examples, "leak", "backlog", 1, prompt="what is the NOISE figure?")  # an MMLU-Pro text: never
        self.add(examples, "g", "gsm8k", 1)
        train, heldout, stats = self.build(1)
        self.assertEqual({r["fingerprint"] for r in train + heldout}, {"gen", "g"})
        self.assertEqual(stats["excluded_general"], 1)

    def test_heldout_never_trained_on_later(self):
        """Night 1's held-out fingerprints are kept out of every later night: as new examples (even under a new reply),
        as replay and as anchors."""
        self.settings.update(heldout_fraction=0.5, replay_fraction=1, anchor_fraction=1)
        examples = self.examples()
        for i in range(10):
            self.add(examples, f"a{i}", "gsm8k", 1)  # the first night: all anchors
        _, heldout, _ = self.build(1)
        held = {r["fingerprint"] for r in heldout}
        self.assertEqual(len(held), 5)
        examples.add(sorted(held)[0], "gsm8k", "Question again?", "Another reply.", "known_answer", "student", 2)
        for i in range(10):
            self.add(examples, f"b{i}", "gsm8k", 2)
        for night, first_new in ((2, 2), (3, 1)):  # 3: as after failed nights, every example is new again
            train, _, _ = sleep.build_dataset(self.folder, night, self.settings, random.Random(0), first_new)
            self.assertTrue(train)
            self.assertEqual(held & {r["fingerprint"] for r in read_jsonl(train)}, set(), night)


import training  # noqa: E402

FAMS = ("gsm8k", "bbh", "mbpp")


class Night(TempFolder):
    """run_night and three_night_test with fakes: FakeTrainer, a fake ask_for, a fake clock."""

    def setUp(self):
        super().setUp()
        (self.folder / "base.gguf").write_bytes(b"GGUF base")
        profile = {**learning.STUDENT_PROFILE, "gguf": str(self.folder / "base.gguf")}
        path = self.folder / self.settings["student_profile"]
        path.parent.mkdir(parents=True)
        path.write_text(json.dumps(profile), encoding="utf-8")
        self.settings.update(train_min_examples=5, exam_hidden_sample=20, exam_visible_sample=8, general_sample=0,
                             heldout_fraction=0)
        for fam in FAMS:
            for half, n in (("hidden", 20), ("visible", 10)):
                learning._write_jsonl(self.folder / "exam" / fam / f"{half}.jsonl",
                                      [{"subject": f"{half}{i}", "text": f"Exam {fam} {half} {i}",
                                        "check": {"type": "answer", "answer": "4"},
                                        "prompt": f"Exam {fam} {half} {i}"} for i in range(n)])
        self.now = T
        self.asked = {}
        self.policy = lambda adapter, fam, i: i < 10 if adapter is None else True  # base: half right; builds: all

    def clock(self):
        self.now += 1
        return self.now

    def ask_for(self, adapter):
        def ask(prompt):
            self.asked[adapter] = self.asked.get(adapter, 0) + 1
            _, fam, _, i = prompt.split()
            return "The answer is 4." if self.policy(adapter, fam, int(i)) else "The answer is 5."
        return ask

    def deps(self, trainer=None):
        return {"unload": lambda: None, "ask_for": self.ask_for, "run_check": None,
                "trainer": trainer or training.FakeTrainer(), "emit": None}

    def work(self, family="gsm8k", n=6):
        self.log(*(log_row(f"{family}-{self.now}-{i}", "pass", self.clock(), family=family) for i in range(n)))

    def store(self):
        return sleep.builds.Builds(self.folder, learning.load_profile(self.folder, self.settings))

    def night(self, trainer=None, deadline=None):
        return sleep.run_night(self.folder, self.deps(trainer), self.settings, self.clock, deadline)

    def test_night_promotes_good_build_and_reports(self):
        self.work()
        report = self.night()
        self.assertEqual(report["outcome"], "promoted", report["reason"])
        store = self.store()
        live = store.live()
        self.assertEqual(live["build_id"], report["build"])
        self.assertEqual(sorted(p.name for p in Path(live["path"]).iterdir()),
                         ["READY", "adapter.gguf", "manifest.json", "train.json"])
        for key in ("base_gguf", "base_sha256_head", "example_set_version", "recipe", "night", "train"):
            self.assertIn(key, live)
        self.assertEqual(live["gate"]["verdict"], "passed")
        self.assertEqual(report["exam"]["live"]["families"]["gsm8k"], 50.0)
        self.assertEqual(report["exam"]["cand"]["families"]["gsm8k"], 100.0)
        self.assertLess(report["gate"]["rules"]["sign_test"]["p"], 0.05)
        md = list((self.folder / "reports").glob("night-*-1.md"))
        self.assertEqual(len(md), 1)
        self.assertTrue(md[0].with_suffix(".json").exists())
        self.assertIn("promoted", md[0].read_text(encoding="utf-8"))

    def test_night_discards_failing_build(self):
        self.policy = lambda adapter, fam, i: i < 10
        self.work()
        report = self.night()
        self.assertEqual(report["outcome"], "discarded")
        store = self.store()
        self.assertIsNone(store.live())
        self.assertFalse(store.is_ready(report["build"]))  # never loadable: manifest kept, adapter deleted
        self.assertEqual(sorted(p.name for p in (store.root / report["build"]).iterdir()),
                         ["REJECTED", "manifest.json", "train.json"])
        self.assertEqual((store.list()[0]["gate"]["verdict"], store.list()[0]["rejected"]), ("rejected", True))

    def test_examples_of_failed_and_skipped_nights_stay_new(self):
        self.work()
        self.assertEqual(self.night(trainer=training.FakeTrainer("busy"))["outcome"], "failed")
        self.work()
        report = self.night()
        self.assertEqual((report["outcome"], report["dataset"]["new"]), ("promoted", 12))  # night 1's six too
        for _ in range(2):
            self.work(n=2)
            self.assertEqual(self.night()["outcome"], "skipped")
        self.work(n=2)
        report = self.night()
        self.assertEqual(report["dataset"]["new"], 6)  # two skipped nights add up and the third trains
        self.assertIn(report["outcome"], sleep.TRAINED)

    def test_errored_live_questions_are_left_out_and_never_cached(self):
        """The base errors on hidden 10..17 (24 of 60); a candidate right exactly there only matches the base's real
        answers, so it must not pass, and the errored exam is never cached."""
        def policy(adapter, fam, i):
            if adapter is None and 10 <= i < 18:
                raise RuntimeError("server down")
            return i < 10 if adapter is None else i < 18
        self.policy = policy
        self.work()
        report = self.night()
        self.assertEqual(report["outcome"], "discarded", report["reason"])
        self.assertEqual(report["gate"]["dropped"], 24)
        self.assertEqual(list((self.store().root / "exam-cache").glob("base-*")), [])

    def test_prune_failure_after_promote_keeps_outcome(self):
        self.work()
        with unittest.mock.patch.object(sleep.builds.Builds, "prune", side_effect=OSError("folder in use")):
            report = self.night()
        self.assertEqual(report["outcome"], "promoted")
        self.assertEqual(report["errors"], ["prune: OSError: folder in use"])
        self.assertEqual(self.store().live()["build_id"], report["build"])

    def test_trainer_gets_only_the_time_left(self):
        self.work()
        called = []
        report = self.night(trainer=lambda *a: called.append(a), deadline=self.now + 30)  # under a minute at train
        self.assertEqual((report["outcome"], called), ("out of time", []))
        self.assertIn("before train", report["reason"])
        self.work()
        given = []

        def trainer(profile, dataset, out, log, settings):
            given.append(settings["trainer_timeout_minutes"])
            return training.FakeTrainer()(profile, dataset, out, log, settings)
        self.night(trainer=trainer, deadline=self.now + 600)
        self.assertLess(given[0], 10)

    def test_changed_base_is_scored_again(self):
        store, items = self.store(), sleep.exam_items(sleep.exam.exam_set(self.folder, self.settings))
        for _ in range(2):
            sleep.live_exam(store, self.deps(), items, self.settings)
        self.assertEqual(self.asked[None], 84)
        (self.folder / "base.gguf").write_bytes(b"GGUF base, another one")
        sleep.live_exam(store, self.deps(), items, self.settings)
        self.assertEqual(self.asked[None], 168)

    def test_trainer_crash_keeps_live_build(self):
        self.work()
        good = self.night()["build"]
        self.work()
        report = self.night(trainer=training.FakeTrainer("crash"))
        self.assertEqual(report["outcome"], "failed")
        self.assertIn("fake crash", report["reason"])
        self.assertIn("fake crash", report["errors"][0])
        store = self.store()
        self.assertEqual(store.live()["build_id"], good)
        self.assertFalse(store.is_ready(report["build"]))

    def test_night_out_of_time_keeps_live(self):
        self.work()
        report = self.night(deadline=self.now + 3)  # passes mid-night
        self.assertEqual(report["outcome"], "out of time")
        self.assertIn("out of time", report["reason"])
        self.assertIsNone(self.store().live())

    def test_too_few_examples_skips_training(self):
        self.work(n=2)
        called = []
        report = self.night(trainer=lambda *a: called.append(a))
        self.assertEqual(report["outcome"], "skipped")
        self.assertIn("not enough examples", report["reason"])
        self.assertEqual(called, [])

    def test_exam_leak_is_failed_night_not_crash(self):
        self.work()
        examples = self.examples()
        examples.add("leak", "gsm8k", "Exam gsm8k hidden 3", "The answer is 4.", "known_answer", "student", 1)
        report = self.night()
        self.assertEqual(report["outcome"], "failed")
        self.assertIn("exam item", report["reason"])

    def test_sort_skips_exam_items(self):
        self.log(log_row("x", "pass", T + 1, goal="  exam GSM8K hidden 3 "), log_row("ok", "pass", T + 2))
        piles = sleep.sort_log(self.folder, 0, 1, self.settings)
        self.assertEqual((piles["exam_skipped"], piles["examples_added"]), (1, 1))
        self.assertEqual([e["fingerprint"] for e in self.examples().new_since(1)], ["ok"])

    def test_live_exam_is_cached(self):
        self.policy = lambda adapter, fam, i: i < 10
        for _ in range(2):
            self.work()
            self.assertEqual(self.night()["outcome"], "discarded")
        self.assertEqual(self.asked[None], 3 * 28)  # the base sat the exam once over two nights

    def three(self, trainer):
        self.settings.update(max_hours=24, work_hours=20)
        deps = {**self.deps(trainer), "work": lambda fam: self.work(fam)}
        return sleep.three_night_test(self.folder, deps, self.settings, list(FAMS), self.clock)

    def test_three_night_test_verdicts(self):
        def trainer(profile, dataset, out, log, settings):
            result = training.FakeTrainer()(profile, dataset, out, log, settings)
            answers = [r["messages"][1]["content"] for r in read_jsonl(Path(dataset))]
            (Path(out) / "adapter.gguf").write_bytes(b"bad" if "The answer is 4." not in answers else b"ok")
            return result

        def night_of(adapter):  # the build folder's night: builds of night k know the first k families
            return int(Path(adapter).parent.name.rsplit("-n", 1)[1])

        served = {}

        def policy(adapter, fam, i, forget=False, drift=False):
            if adapter is None:
                return i < 10
            if Path(adapter).read_bytes() in (b"bad", b"perfect"):
                return Path(adapter).read_bytes() == b"perfect"
            k = night_of(adapter)
            if forget and k == 3 and fam == "gsm8k":
                return i < 12
            return FAMS.index(fam) < k and i < 18 or i < 10  # never perfect: a perfect build could still gain

        cases = {"pass": ({}, {}, True), "forget": ({"forget": True}, {"gate_family_drop": 100, "gate_p": None}, False),
                 "bad_build": ({}, {}, False), "rollback": ({"drift": True}, {}, False)}
        for case, (flags, over, all_pass) in cases.items():
            with self.subTest(case):
                self.setUp()
                self.settings.update(over)
                served.clear()

                def counted(adapter, fam, i, flags=flags):
                    if flags.get("drift") and adapter and night_of(adapter) == 2 and served.get("rescore"):
                        return False
                    return policy(adapter, fam, i, **flags)
                self.policy = counted
                use = trainer
                if case == "bad_build":
                    def use(profile, dataset, out, log, settings):
                        result = trainer(profile, dataset, out, log, settings)
                        if (Path(out) / "adapter.gguf").read_bytes() == b"bad":
                            (Path(out) / "adapter.gguf").write_bytes(b"perfect")  # the bad data trains a build the gate passes
                        return result
                original = sleep.exam.run_exam

                def run_exam(ask, items, run_check, settings):
                    served["rescore"] = served.get("rescore") or len(items) == 30
                    return original(ask, items, run_check, settings)
                sleep.exam.run_exam = run_exam
                try:
                    verdict = self.three(use)
                finally:
                    sleep.exam.run_exam = original
                self.assertEqual([n["outcome"] for n in verdict["nights"]], ["promoted"] * 3, verdict["nights"])
                failing = {name for name, c in verdict["conditions"].items() if not c["pass"]}
                self.assertEqual(failing, set() if all_pass else {case}, verdict["conditions"])
                self.assertEqual(verdict["pass"], all_pass)
                self.assertTrue((self.folder / "three-night-test.json").exists())

    def test_kb_tidy_expires_old_claims(self):
        import knowledge
        kb = knowledge.Knowledge(self.folder)
        self.addCleanup(kb.close)
        kb.add("bbc", "u/old", "t", "old", "2000-01-01T00:00:00+00:00", "feed", 1.0)
        kb.add("bbc", "u/new", "t", "new", "2999-01-01T00:00:00+00:00", "feed", 1.0)
        kb.add("site", "u/page", "t", "v1", "2000-01-01T00:00:00+00:00", "fetched", 1.0, "h1")
        kb.add("site", "u/page", "t", "v2", "2000-01-02T00:00:00+00:00", "fetched", 2.0, "h2")
        self.assertEqual(sleep._tidy(self.folder, self.settings, 2e9), 2)
        self.assertEqual(sorted(c["text"] for c in kb.claims(10, 0)), ["new", "v2"])

    def test_corrupt_answers(self):
        self.assertEqual(sleep.corrupt("The answer is 41."), "The answer is 42.")
        self.assertEqual(sleep.corrupt("The answer is (B)."), "The answer is (c).")
        self.assertEqual(sleep.corrupt("```python\ndef f(x):\n    return x\n```"), "```python\ndef f(x):\n    pass\n```")
        self.assertEqual(sleep.corrupt("The answer is True."), "The answer is none.")


if __name__ == "__main__":
    unittest.main()
