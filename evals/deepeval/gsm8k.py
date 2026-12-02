"""GSM8K slice against the local model. Exact-match scoring, no judge.

    .venv\\Scripts\\python gsm8k.py [n_problems] [n_shots]
"""
import sys

from local import model  # sets the offline / telemetry env vars first

from datasets import load_dataset
from deepeval.benchmarks import GSM8K

n_problems = int(sys.argv[1]) if len(sys.argv) > 1 else 20
n_shots = int(sys.argv[2]) if len(sys.argv) > 2 else 3

bench = GSM8K(n_problems=n_problems, n_shots=n_shots, enable_cot=True)
bench.dataset = load_dataset("openai/gsm8k", "main")  # DeepEval asks for the old "gsm8k" alias; the cache holds openai/gsm8k
m = model()
bench.evaluate(model=m)
print(f"\nGSM8K  model={m.get_model_name()}  problems={n_problems}  shots={n_shots}  score={bench.overall_score:.3f}")
print(bench.predictions.to_string(max_colwidth=60))
