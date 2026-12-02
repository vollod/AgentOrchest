"""SPIKE (phase 0, throwaway): score a llama-server on the held-out GSM8K rows. Standard library only."""
import argparse
import json
import re
import urllib.request
from pathlib import Path

NUMBER = r"-?\$?\d[\d,]*(?:\.\d+)?"


def normalise(number: str) -> str:
    n = number.replace(",", "").replace("$", "")
    if "." in n:
        n = n.rstrip("0").rstrip(".")
    return n


def extract_answer(text: str) -> str | None:
    """The number after the last 'The answer is', else the reply's last number."""
    marked = re.findall(r"answer is\s*(" + NUMBER + ")", text, re.I)
    found = marked or re.findall(NUMBER, text)
    return normalise(found[-1]) if found else None


def ask(url: str, question: str, max_tokens: int) -> tuple[str, bool]:
    body = {"messages": [{"role": "user", "content": question}], "temperature": 0, "max_tokens": max_tokens,
            "chat_template_kwargs": {"enable_thinking": False}}
    req = urllib.request.Request(url.rstrip("/") + "/v1/chat/completions", json.dumps(body).encode(),
                                 {"Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=600) as r:
        choice = json.load(r)["choices"][0]
    return choice["message"]["content"] or "", choice.get("finish_reason") == "length"


def score(url: str, data: Path, label: str, max_tokens: int) -> None:
    rows = [json.loads(l) for l in open(data, encoding="utf-8")]
    answers, truncated = [], 0
    for row in rows:
        reply, cut = ask(url, row["question"], max_tokens)
        truncated += cut
        got = extract_answer(reply)
        answers.append({"id": row["id"], "got": got, "want": row["answer"], "ok": got == normalise(row["answer"]),
                        "truncated": cut, "reply": reply})
    correct = sum(a["ok"] for a in answers)
    result = {"label": label, "correct": correct, "total": len(rows), "percent": round(100 * correct / len(rows), 1),
              "truncated": truncated, "answers": answers}
    (data.parent / f"score-{label}.json").write_text(json.dumps(result, indent=1), encoding="utf-8")
    print(f"{label}: {correct}/{len(rows)} = {result['percent']}% (truncated {truncated})")


def self_check() -> None:
    assert extract_answer("The answer is 1,200.") == "1200"
    assert extract_answer("so $3.50 total. The answer is $3.50") == "3.5"
    assert extract_answer("The answer is -4") == "-4"
    assert extract_answer("12 apples, then 7. The answer is 7.") == "7"
    assert extract_answer("no number here") is None
    assert extract_answer("She has 5, then 3 more, so 8 in all.") == "8"
    assert extract_answer("The answer is 40.00") == "40"
    print("ok")


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("--self-check", action="store_true")
    p.add_argument("--url", default="http://127.0.0.1:8930")
    p.add_argument("--data", type=Path, default=Path(__file__).parent / "out" / "heldout.jsonl")
    p.add_argument("--label")
    p.add_argument("--max-tokens", type=int, default=768)
    a = p.parse_args()
    self_check() if a.self_check else score(a.url, a.data, a.label, a.max_tokens)
