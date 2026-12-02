# DeepEval

Capability tests for local models with [DeepEval](https://deepeval.com/docs/introduction). It has its own
virtual environment; Agent Orchestrator's engine stays standard-library only.

The model under test is whatever is loaded on the app's chat llama-server (`http://127.0.0.1:8899/v1`).
The LLM-as-judge metrics use DeepSeek V4.1 Flash 1017 on OpenRouter. Benchmarks such as GSM8K score by
exact match and need no judge. Telemetry is off, and benchmarks read only the local Hugging Face cache.

## Setup (once)

```powershell
cd "Y:\Programs\Agent Setup\evals\deepeval"
py -3.12 -m venv .venv
.venv\Scripts\python -m pip install -r requirements.txt
copy .env.example .env   # then put your OpenRouter key in JUDGE_API_KEY
```

## Run

Load a chat model in Agent Orchestrator first.

```powershell
.venv\Scripts\python gsm8k.py 20 3          # GSM8K: 20 problems, 3-shot, chain of thought
.venv\Scripts\deepeval test run test_example.py   # 2 questions, GEval (judge) + regex check
```

Each judged test case sends its question, expected answer and the model's answer to OpenRouter.

To test another server, set `EVAL_BASE_URL`, `EVAL_MODEL` or `EVAL_API_KEY` in `.env`. For a model
served by Strata use `EVAL_BASE_URL=http://127.0.0.1:8080/v1` and Strata's key in `EVAL_API_KEY`.
Without `JUDGE_BASE_URL` the judge is the model under test, and nothing leaves the PC.

## Results

| Date | Model | Run | Score |
|---|---|---|---|
| 2026-12-01 | qwen3.8-flash-next-iq3_xxs (Strata) | GSM8K, first 20 test problems, 3-shot, CoT | 0.95 (19/20) |
| 2026-12-01 | qwen3.8-flash-next-iq3_xxs (Strata) | `test_example.py`, judge DeepSeek V4.1 Flash 1017 | 2/2 passed, GEval 1.0 on both |

## Files

- `local.py`: builds models from the `EVAL_*` and `JUDGE_*` settings. Its `SchemaModel` asks the server
  for schema-constrained JSON, which DeepEval's own `LocalModel` does not, so local models stop failing
  with "invalid JSON".
- `gsm8k.py`: the GSM8K benchmark. Other DeepEval benchmarks (MMLU, BBH and so on) download their
  datasets from Hugging Face on first use. Unset `HF_HUB_OFFLINE` to allow that.
- `test_example.py`: the example eval. Add cases to `CASES`.
