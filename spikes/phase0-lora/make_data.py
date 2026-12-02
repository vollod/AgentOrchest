"""SPIKE (phase 0, throwaway): split GSM8K into 200 training rows and 250 held-out rows.

Held-out rows come from the test split, which is never trained on. Writes out/train.jsonl, out/heldout.jsonl, out/data.json.
"""
import argparse
import json
import random
import re
from pathlib import Path

OUT = Path(__file__).parent / "out"


def to_row(question: str, raw_answer: str) -> dict:
    """GSM8K row -> {question, solution, answer}: calculator notes stripped, '#### N' becomes 'The answer is N.'"""
    work, answer = raw_answer.rsplit("####", 1)
    answer = answer.strip().replace(",", "")
    work = re.sub(r"<<[^>]*>>", "", work).strip()
    return {"question": question.strip(), "solution": f"{work}\nThe answer is {answer}.", "answer": answer}


def self_check() -> None:
    row = to_row("Natalia sold clips...", "Natalia sold 48/2 = <<48/2=24>>24 clips in May.\n"
                 "Natalia sold 48+24 = <<48+24=72>>72 clips altogether.\n#### 72")
    assert "<<" not in row["solution"], row
    assert row["answer"] == "72", row
    assert row["solution"].endswith("altogether.\nThe answer is 72."), row
    assert to_row("q", "x\n#### 1,200")["answer"] == "1200"
    print("ok")


def main(train_n: int, heldout_n: int, seed: int) -> None:
    from datasets import load_dataset  # spike venv only
    ds = load_dataset("openai/gsm8k", "main")
    rng = random.Random(seed)
    train_ids = rng.sample(range(len(ds["train"])), train_n)
    heldout_ids = rng.sample(range(len(ds["test"])), heldout_n)
    OUT.mkdir(exist_ok=True)
    for name, split, ids in (("train", "train", train_ids), ("heldout", "test", heldout_ids)):
        with open(OUT / f"{name}.jsonl", "w", encoding="utf-8") as f:
            for i in ids:
                item = ds[split][i]
                f.write(json.dumps({"id": f"{split}-{i}", **to_row(item["question"], item["answer"])}) + "\n")
    (OUT / "data.json").write_text(json.dumps({"source": "openai/gsm8k main", "licence": "MIT", "seed": seed,
                                               "train_ids": train_ids, "heldout_ids": heldout_ids}, indent=1))
    questions = [{json.loads(l)["question"] for l in open(OUT / f"{n}.jsonl", encoding="utf-8")} for n in ("train", "heldout")]
    assert not questions[0] & questions[1], "a question is in both files"
    print(f"train {train_n}, heldout {heldout_n}")


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("--self-check", action="store_true")
    p.add_argument("--train", type=int, default=200)
    p.add_argument("--heldout", type=int, default=250)
    p.add_argument("--seed", type=int, default=0)
    a = p.parse_args()
    self_check() if a.self_check else main(a.train, a.heldout, a.seed)
