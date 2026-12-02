"""Self-learning, phase 3: the exam, its scores and the gate a new build must pass to be promoted.

Each family's exam is a fixed sample of exam/<family>/hidden.jsonl and visible.jsonl; the general-ability set is a fixed
sample of general/mmlu_pro.jsonl (MMLU-Pro, never trained on). While that file is missing, or general_source is not
"mmlu_pro", it falls back to every item of the BBH tasks in general_bbh_tasks (both exam halves and their non-exam
problems, none of which is ever trained on); only then are those items left out of the bbh family's exam.
Standard library only.
"""
from __future__ import annotations

import json
import math
import random
import statistics
from pathlib import Path
from typing import Callable

import learning

HALVES = {"hidden": "exam_hidden_sample", "visible": "exam_visible_sample"}


def _item(family: str, row: dict) -> dict:
    return {"id": f"{family}/{row['subject']}", "family": family, "subject": row["subject"],
            "prompt": row.get("prompt") or learning.student_prompt(row["text"], row["check"]), "check": row["check"]}


def _sample(items: list[dict], n: int, seed: str) -> list[dict]:
    """A fixed sample: the same items for the same files and seed (string seeds are stable across processes)."""
    items = sorted(items, key=lambda i: i["id"])
    return random.Random(seed).sample(items, min(n, len(items)))


def exam_set(folder: Path, settings: dict) -> dict:
    """{"hidden": {family: [items]}, "visible": {family: [items]}, "general": [items], "general_source": "mmlu_pro" or
    "bbh-fallback"}; items carry id, prompt, check."""
    folder = Path(folder)
    mmlu = folder / "general" / "mmlu_pro.jsonl"
    use_mmlu = settings["general_source"] == "mmlu_pro" and mmlu.exists()
    general_tasks = set() if use_mmlu else set(settings["general_bbh_tasks"])
    seed, general = settings["exam_seed"], {}

    def is_general(family: str, row: dict) -> bool:
        return family == "bbh" and row["subject"].split("/")[0] in general_tasks

    result = {half: {} for half in HALVES}
    for exam_dir in sorted(p for p in (folder / "exam").glob("*") if p.is_dir()):
        family = exam_dir.name
        for half, key in HALVES.items():
            items = []
            for row in learning._read_jsonl(exam_dir / f"{half}.jsonl"):
                item = _item(family, row)
                if is_general(family, row):
                    general[item["id"]] = item
                else:
                    items.append(item)
            result[half][family] = _sample(items, settings[key], f"{seed}:{family}:{half}")
    for task in sorted(general_tasks):
        path = folder / "problem-sets" / "bbh" / f"{task}.json"
        if path.exists():
            for i, ex in enumerate(json.loads(path.read_text(encoding="utf-8"))["examples"]):
                item = _item("bbh", {"subject": f"{task}/{i}", "text": ex["input"],
                                     "check": {"type": "answer", "answer": str(ex["target"])}})
                general.setdefault(item["id"], item)  # an exam row keeps its own stored prompt
    if use_mmlu:
        general = {r["subject"]: _item("general", r) for r in learning._read_jsonl(mmlu)}
    result["general"] = _sample(list(general.values()), settings["general_sample"], f"{seed}:general")
    result["general_source"] = "mmlu_pro" if use_mmlu else "bbh-fallback"
    return result


def run_exam(ask: Callable[[str], str], items: list[dict], run_check: Callable[[str, float], tuple[int | None, str]],
             settings: dict) -> dict:
    """{id: {"ok", "family"}} graded by learning.grade. An item whose ask raises counts wrong with an "error" note; once
    more than half the items have errored this raises instead (a broken server must not look like a bad build).
    A run_check failure (the sandbox, not the student) propagates."""
    results, errors = {}, 0
    for item in items:
        try:
            reply = ask(item["prompt"])
        except Exception as e:
            errors += 1
            if errors * 2 > len(items):
                raise RuntimeError(f"the exam stopped: {errors} of {len(items)} questions errored, last: {e!r}") from e
            results[item["id"]] = {"ok": False, "family": item["family"], "error": repr(e)}
            continue
        verdict = learning.grade(item, reply, run_check, settings)["verdict"]
        results[item["id"]] = {"ok": verdict == "pass", "family": item["family"]}
    return results


def _percent(results) -> float:
    results = list(results)
    return round(100.0 * sum(r["ok"] for r in results) / len(results), 9) if results else 0.0


def _by_family(results: dict) -> dict:
    families = {}
    for r in results.values():
        families.setdefault(r["family"], []).append(r)
    return {f: _percent(rs) for f, rs in sorted(families.items())}


def score(results: dict) -> dict:
    """One build's {"hidden", "visible", "general"} results as percents: hidden per family and pooled, visible per family
    and pooled, general, and gap = visible - hidden. An empty section scores 0."""
    hidden, visible = _percent(results["hidden"].values()), _percent(results["visible"].values())
    return {"families": _by_family(results["hidden"]), "hidden": hidden,
            "visible_families": _by_family(results["visible"]), "visible": visible,
            "general": _percent(results["general"].values()), "gap": round(visible - hidden, 9)}


def sign_test_p(wins: int, losses: int) -> float:
    """Exact one-sided binomial p (p = 0.5) of at least `wins` wins among the discordant pairs; 1.0 when wins <= losses."""
    if wins <= losses:
        return 1.0
    n = wins + losses
    return sum(math.comb(n, k) for k in range(wins, n + 1)) / 2 ** n


def gate(live: dict, cand: dict, settings: dict) -> dict:
    """The spec's four rules plus the added sign test on the paired hidden answers (gate_p null turns it off). A question
    that errored on either side (run_exam's "error") is left out of both builds' scores: it is no answer, so it can be
    neither a win nor a loss; "dropped" counts them."""
    errored = {half: {i for side in (live, cand) for i, r in side[half].items() if "error" in r} for half in live}
    live, cand = ({half: {i: r for i, r in side[half].items() if i not in errored[half]} for half in side}
                  for side in (live, cand))
    sl, sc = score(live), score(cand)
    families = sorted(set(sl["families"]) | set(sc["families"]))
    drops = {f: round(sl["families"].get(f, 0.0) - sc["families"].get(f, 0.0), 9) for f in families}
    worst = max(drops, key=drops.get) if drops else None
    gain = round(sc["hidden"] - sl["hidden"], 9)
    general_drop = round(sl["general"] - sc["general"], 9)
    widen = round(sc["gap"] - sl["gap"], 9)
    paired = live["hidden"].keys() & cand["hidden"].keys()
    wins = sum(cand["hidden"][i]["ok"] and not live["hidden"][i]["ok"] for i in paired)
    losses = sum(live["hidden"][i]["ok"] and not cand["hidden"][i]["ok"] for i in paired)
    p, gate_p = sign_test_p(wins, losses), settings.get("gate_p")
    rules = {
        "gain": {"ok": gain >= settings["gate_min_gain"], "value": gain, "threshold": settings["gate_min_gain"]},
        "family_drop": {"ok": worst is None or drops[worst] <= settings["gate_family_drop"], "family": worst,
                        "value": drops.get(worst, 0.0), "threshold": settings["gate_family_drop"]},
        "general_drop": {"ok": general_drop <= settings["gate_general_drop"], "value": general_drop,
                         "threshold": settings["gate_general_drop"]},
        "gap_widen": {"ok": widen <= settings["gate_gap_widen"], "value": widen, "threshold": settings["gate_gap_widen"]},
        "sign_test": {"ok": gate_p is None or p < gate_p, "p": p, "wins": wins, "losses": losses, "threshold": gate_p,
                      "off": gate_p is None},
    }
    return {"pass": all(r["ok"] for r in rules.values()), "rules": rules, "scores": {"live": sl, "cand": sc},
            "dropped": sum(map(len, errored.values()))}


def calibrate(first: dict, second: dict, settings: dict, power: float = 0.8) -> dict:
    """Noise of one build scored twice: first and second are run_exam results ({id: {"ok"}}) of the same questions.

    rate d = disagreements / n paired questions. Between two builds that are truly equal, each question flips with
    probability about d and either way equally, so the score difference (wins - losses) / n has standard deviation
    sqrt(d / n). The smallest gain the gate can reliably tell from noise (one-sided at gate_p, or 0.05 when the sign
    test is off, with the given power) is (z(1 - alpha) + z(power)) * 100 * sqrt(d / n) points, and the n needed for
    that to reach gate_min_gain is d * ((z(1 - alpha) + z(power)) * 100 / gate_min_gain) ** 2. Rough: d is measured, and
    a real candidate disagrees with the live build more often than the live build with itself.
    """
    paired = sorted(first.keys() & second.keys())
    n = len(paired)
    disagree = sum(first[i]["ok"] != second[i]["ok"] for i in paired)
    rate = disagree / n if n else 0.0
    z = statistics.NormalDist()
    k = z.inv_cdf(1 - (settings.get("gate_p") or 0.05)) + z.inv_cdf(power)
    min_gain = settings["gate_min_gain"]
    detectable = k * 100 * math.sqrt(rate / n) if n else math.inf
    result = {"n": n, "disagree": disagree, "rate": rate,
              "noise_sd_points": 100 * math.sqrt(rate / n) if n else math.inf, "min_detectable_points": detectable,
              "min_gain": min_gain}
    if not min_gain:  # any gain passes the gain rule: there is no size to resolve
        return {**result, "resolvable": True, "needed_n": None,
                "note": "gate_min_gain is 0: the gain rule passes any gain, so no exam size is needed for it"}
    return {**result, "resolvable": detectable <= min_gain, "needed_n": math.ceil(rate * (k * 100 / min_gain) ** 2)}
