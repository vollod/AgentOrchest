"""Tests for exam.py (self-learning phase 3: exam samples, scoring, gate). Temp folders and fakes only."""
import json
import math
import tempfile
import unittest
from fractions import Fraction
from pathlib import Path

import exam
import learning


def write_jsonl(path: Path, rows: list[dict]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text("".join(json.dumps(r) + "\n" for r in rows), encoding="utf-8")


def row(family: str, subject: str, answer: str = "4") -> dict:
    check = {"type": "answer", "answer": answer}
    return {"subject": subject, "text": f"Question {subject}?", "check": check, "family": family,
            "prompt": learning.student_prompt(f"Question {subject}?", check)}


def settings(**over) -> dict:
    return {**learning.DEFAULTS, **over}


def section(**families) -> dict:
    """Results for one section: family=(n, range of the indices answered right)."""
    return {f"{fam}/{i}": {"ok": i in right, "family": fam} for fam, (n, right) in families.items() for i in range(n)}


def build(hidden: dict, visible: dict, general: dict) -> dict:
    return {"hidden": section(**hidden), "visible": section(**visible), "general": section(**general)}


class ExamSetTest(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.folder = Path(tmp.name)
        ex = self.folder / "exam"
        write_jsonl(ex / "gsm8k" / "hidden.jsonl", [row("gsm8k", f"test/{i}") for i in range(300)])
        write_jsonl(ex / "gsm8k" / "visible.jsonl", [row("gsm8k", f"test/{i}") for i in range(300, 450)])
        write_jsonl(ex / "mbpp" / "hidden.jsonl", [row("mbpp", str(i)) for i in range(5)])
        write_jsonl(ex / "mbpp" / "visible.jsonl", [row("mbpp", str(i)) for i in range(5, 9)])
        # bbh: general tasks appear in both exam halves, plus a non-general task
        write_jsonl(ex / "bbh" / "hidden.jsonl", [row("bbh", "date_understanding/1"), row("bbh", "snarks/0")]
                    + [row("bbh", f"boolean_expressions/{i}") for i in range(10)])
        write_jsonl(ex / "bbh" / "visible.jsonl", [row("bbh", "navigate/2")]
                    + [row("bbh", f"boolean_expressions/{i}") for i in range(10, 16)])
        sets = self.folder / "problem-sets" / "bbh"
        sets.mkdir(parents=True)
        for task, n in (("date_understanding", 4), ("navigate", 3), ("snarks", 2), ("boolean_expressions", 20)):
            (sets / f"{task}.json").write_text(json.dumps(
                {"examples": [{"input": f"{task} q{i}", "target": "(A)"} for i in range(n)]}), encoding="utf-8")

    def test_exam_sample_is_fixed_across_nights(self):
        s = settings(exam_hidden_sample=200, exam_visible_sample=100, general_sample=5)
        first, second = exam.exam_set(self.folder, s), exam.exam_set(self.folder, s)
        self.assertEqual(first, second)
        self.assertEqual(len(first["hidden"]["gsm8k"]), 200)
        self.assertEqual(len(first["visible"]["gsm8k"]), 100)
        self.assertEqual(len({i["id"] for i in first["hidden"]["gsm8k"]}), 200)
        self.assertEqual(len(first["hidden"]["mbpp"]), 5)  # a smaller file: all of it
        self.assertEqual(len(first["visible"]["mbpp"]), 4)
        self.assertEqual(len(first["general"]), 5)
        item = first["hidden"]["gsm8k"][0]
        self.assertTrue(item["id"].startswith("gsm8k/test/"))
        self.assertEqual(item["check"], {"type": "answer", "answer": "4"})
        self.assertIn("The answer is", item["prompt"])
        other = exam.exam_set(self.folder, settings(exam_seed=1, exam_hidden_sample=200))
        self.assertNotEqual({i["id"] for i in other["hidden"]["gsm8k"]}, {i["id"] for i in first["hidden"]["gsm8k"]})

    def test_general_items_not_in_family_exam(self):
        s = settings(general_sample=300)
        sets = exam.exam_set(self.folder, s)
        general = {i["id"] for i in sets["general"]}
        family = {i["id"] for half in ("hidden", "visible") for items in sets[half].values() for i in items}
        self.assertFalse(general & family)
        tasks = set(s["general_bbh_tasks"])
        self.assertFalse({i for i in family if i.split("/")[1] in tasks})
        # both exam halves and the non-exam problems of the general tasks, nothing else
        self.assertEqual(general, {f"bbh/{t}/{i}" for t, n in (("date_understanding", 4), ("navigate", 3), ("snarks", 2))
                                   for i in range(n)})
        self.assertEqual(len(sets["hidden"]["bbh"]), 10)
        self.assertEqual(len(sets["visible"]["bbh"]), 6)
        self.assertEqual(len(exam.exam_set(self.folder, settings(general_sample=4))["general"]), 4)

    def write_mmlu(self, n: int = 400) -> None:
        write_jsonl(self.folder / "general" / "mmlu_pro.jsonl",
                    [{"subject": f"mmlu_pro/{i}", "text": f"Q{i}?\nOptions:\n(A) x\n(B) y", "category": "law",
                      "check": {"type": "answer", "answer": "AB"[i % 2]}} for i in range(n)])

    def test_general_set_uses_mmlu_when_present(self):
        self.write_mmlu()
        s = settings(general_sample=300)
        sets = exam.exam_set(self.folder, s)
        self.assertEqual(sets["general_source"], "mmlu_pro")
        self.assertEqual(sets, exam.exam_set(self.folder, s))  # a fixed sample
        general = sets["general"]
        self.assertEqual(len({i["id"] for i in general}), 300)
        self.assertTrue(all(i["id"].startswith("general/mmlu_pro/") and i["family"] == "general" for i in general))
        item = next(i for i in general if i["subject"] == general[0]["subject"])
        n = int(item["subject"].split("/")[1])
        self.assertEqual(item["check"], {"type": "answer", "answer": "AB"[n % 2]})
        self.assertEqual(item["prompt"], learning.student_prompt(f"Q{n}?\nOptions:\n(A) x\n(B) y", item["check"]))
        other = exam.exam_set(self.folder, settings(general_sample=300, exam_seed=1))["general"]
        self.assertNotEqual({i["id"] for i in other}, {i["id"] for i in general})
        # the BBH general tasks are no longer held out of the bbh family exam
        self.assertEqual((len(sets["hidden"]["bbh"]), len(sets["visible"]["bbh"])), (12, 7))

    def test_general_set_falls_back_to_bbh(self):
        for folder_has_mmlu, source in ((False, "mmlu_pro"), (True, "bbh")):
            if folder_has_mmlu:
                self.write_mmlu()
            sets = exam.exam_set(self.folder, settings(general_sample=300, general_source=source))
            self.assertEqual(sets["general_source"], "bbh-fallback")
            self.assertEqual(len(sets["general"]), 9)
            self.assertTrue(all(i["id"].startswith("bbh/") for i in sets["general"]))
            self.assertEqual((len(sets["hidden"]["bbh"]), len(sets["visible"]["bbh"])), (10, 6))


class GateTest(unittest.TestCase):
    # live: 50% everywhere, gap 0
    LIVE = build({"a": (100, range(50)), "b": (100, range(50))}, {"a": (100, range(50))}, {"bbh": (100, range(50))})

    def check(self, cand: dict, failing: set[str], **over):
        result = exam.gate(self.LIVE, cand, settings(**over))
        self.assertEqual({k for k, r in result["rules"].items() if not r["ok"]}, failing, result["rules"])
        self.assertEqual(result["pass"], not failing)
        return result

    def test_gate_each_rule(self):
        good = build({"a": (100, range(60)), "b": (100, range(50))}, {"a": (100, range(55))}, {"bbh": (100, range(50))})
        r = self.check(good, set())
        self.assertEqual(r["rules"]["gain"]["value"], 5.0)
        self.assertEqual((r["rules"]["sign_test"]["wins"], r["rules"]["sign_test"]["losses"]), (10, 0))
        # gain alone: 15 straight wins over 2000 hidden questions is significant but only 0.75 points
        live = build({"a": (1000, range(500)), "b": (1000, range(500))}, {"a": (10, range(5))}, {"bbh": (10, range(5))})
        cand = build({"a": (1000, range(515)), "b": (1000, range(500))}, {"a": (10, range(5))}, {"bbh": (10, range(5))})
        r = exam.gate(live, cand, settings())
        self.assertEqual({k for k, v in r["rules"].items() if not v["ok"]}, {"gain"})
        self.assertFalse(r["pass"])
        # one family drops 3 points while the pool gains
        r = self.check(build({"a": (100, range(70)), "b": (100, range(47))}, {"a": (100, range(60))},
                             {"bbh": (100, range(50))}), {"family_drop"})
        self.assertEqual((r["rules"]["family_drop"]["family"], r["rules"]["family_drop"]["value"]), ("b", 3.0))
        # the general set drops 2 points
        self.check(build({"a": (100, range(60)), "b": (100, range(50))}, {"a": (100, range(55))},
                         {"bbh": (100, range(48))}), {"general_drop"})
        # hidden +5, visible +9: the gap widens by 4
        r = self.check(build({"a": (100, range(60)), "b": (100, range(50))}, {"a": (100, range(59))},
                             {"bbh": (100, range(50))}), {"gap_widen"})
        self.assertEqual(r["rules"]["gap_widen"]["value"], 4.0)

    def test_sign_test_blocks_noise_gain(self):
        # 6 wins (a/50..55) against 4 losses (a/0..3): +2 points, well inside the noise
        cand = build({"a": (100, range(4, 56)), "b": (100, range(50))}, {"a": (100, range(50))},
                     {"bbh": (100, range(50))})
        r = self.check(cand, {"sign_test"}, gate_p=0.05)
        self.assertEqual(r["rules"]["gain"]["value"], 1.0)
        st = r["rules"]["sign_test"]
        self.assertEqual((st["wins"], st["losses"]), (6, 4))
        self.assertAlmostEqual(st["p"], 386 / 1024)
        r = self.check(cand, set(), gate_p=None)
        self.assertTrue(r["rules"]["sign_test"]["off"])

    def test_errored_questions_left_out_of_the_gate(self):
        """Live's a/50..59 errored (no answer): a candidate right on them gains nothing, it only matches live."""
        live = build({"a": (100, range(50)), "b": (100, range(50))}, {"a": (100, range(50))}, {"bbh": (100, range(50))})
        for i in range(50, 60):
            live["hidden"][f"a/{i}"]["error"] = "RuntimeError('server down')"
        cand = build({"a": (100, range(60)), "b": (100, range(50))}, {"a": (100, range(50))}, {"bbh": (100, range(50))})
        r = exam.gate(live, cand, settings())
        self.assertEqual(r["dropped"], 10)
        self.assertEqual(r["rules"]["gain"]["value"], 0.0)
        self.assertEqual((r["rules"]["sign_test"]["wins"], r["rules"]["sign_test"]["losses"]), (0, 0))
        self.assertFalse(r["pass"])


class SignTestTest(unittest.TestCase):
    def test_sign_test_p_values(self):
        self.assertAlmostEqual(exam.sign_test_p(6, 4), 386 / 1024)
        self.assertAlmostEqual(exam.sign_test_p(5, 0), 1 / 32)
        self.assertAlmostEqual(exam.sign_test_p(8, 2), 56 / 1024)
        self.assertAlmostEqual(exam.sign_test_p(10, 0), 1 / 1024)
        self.assertAlmostEqual(exam.sign_test_p(60, 40), float(sum(Fraction(math.comb(100, k), 2 ** 100)
                                                                   for k in range(60, 101))))
        self.assertEqual(exam.sign_test_p(4, 6), 1.0)
        self.assertEqual(exam.sign_test_p(3, 3), 1.0)
        self.assertEqual(exam.sign_test_p(0, 0), 1.0)


class RunExamTest(unittest.TestCase):
    ITEMS = [{"id": f"gsm8k/test/{i}", "family": "gsm8k", "prompt": f"q{i}", "check": {"type": "answer", "answer": "4"}}
             for i in range(3)]

    def no_sandbox(self, program, timeout):
        raise AssertionError("answer checks never run code")

    def test_run_exam_errors(self):
        def ask(prompt):
            if prompt == "q1":
                raise ConnectionError("server dropped")
            return "The answer is 4." if prompt == "q0" else "The answer is 5."
        results = exam.run_exam(ask, self.ITEMS, self.no_sandbox, settings())
        self.assertEqual(results["gsm8k/test/0"], {"ok": True, "family": "gsm8k"})
        self.assertFalse(results["gsm8k/test/1"]["ok"])
        self.assertIn("server dropped", results["gsm8k/test/1"]["error"])
        self.assertEqual(results["gsm8k/test/2"], {"ok": False, "family": "gsm8k"})

        def broken(prompt):
            if prompt != "q0":
                raise ConnectionError("down")
            return "The answer is 4."
        with self.assertRaises(RuntimeError):
            exam.run_exam(broken, self.ITEMS, self.no_sandbox, settings())

    def test_score(self):
        s = exam.score(build({"a": (100, range(60)), "b": (100, range(40))}, {"a": (10, range(8))},
                             {"bbh": (4, range(1))}))
        self.assertEqual(s["families"], {"a": 60.0, "b": 40.0})
        self.assertEqual((s["hidden"], s["visible"], s["general"], s["gap"]), (50.0, 80.0, 25.0, 30.0))


class CalibrateTest(unittest.TestCase):
    def test_calibrate_disagreement(self):
        first = section(a=(100, range(50)))
        second = section(a=(100, range(5, 55)))  # 10 of 100 answers flip
        c = exam.calibrate(first, second, settings())
        self.assertEqual((c["n"], c["disagree"]), (100, 10))
        self.assertAlmostEqual(c["rate"], 0.1)
        # 100 * sqrt(0.1 / 100) * (z(0.95) + z(0.80)) = 3.162 * 2.486
        self.assertAlmostEqual(c["min_detectable_points"], 7.86, places=2)
        self.assertFalse(c["resolvable"])
        self.assertGreater(c["needed_n"], 100)
        same = exam.calibrate(first, dict(first), settings())
        self.assertEqual((same["rate"], same["resolvable"]), (0.0, True))

    def test_calibrate_with_zero_min_gain(self):
        c = exam.calibrate(section(a=(100, range(50))), section(a=(100, range(5, 55))), settings(gate_min_gain=0))
        self.assertEqual((c["needed_n"], c["resolvable"]), (None, True))
        self.assertIn("gate_min_gain is 0", c["note"])


if __name__ == "__main__":
    unittest.main()
