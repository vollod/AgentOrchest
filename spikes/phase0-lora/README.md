# SPIKE — self-learning phase 0. Throwaway; not app code.

Nothing here ships (publish.ps1 builds only the launcher) and nothing in the app imports it.
Plan: `docs/superpowers/plans/2026-11-29-self-learning-phase0-spike.md`.
Spec: `docs/Self-Learning Small Model Design Spec (Gemma 4 E2B first).md`, Phases row 0.

Train one LoRA on Gemma 4 E2B from 200 GSM8K examples, load it in llama-server as an adapter (`--lora`) and as a merged
GGUF, and score both against the base on 250 held-out GSM8K test questions.

- Venv: `spikes/phase0-lora/.venv` (Python 3.12, gitignored). Pinned versions: `requirements.txt`.
- Data: `spikes/phase0-lora/out/` (gitignored). GSM8K, `openai/gsm8k` config `main`, MIT licence.
- Models and builds: `W:\.llm_models\spike-phase0\`.

**Memory gate.** `train.py` refuses to start when more than `--max-idle-gb` (default 2GB) of video memory is in use.
Desktop apps (browsers, Steam, the shell) hold about 1.7GB on this PC with no model loaded, so the 1GB the plan proposed
was raised to 2GB (ruling of 2026-11-29). The idle figure is measured right before training and reported with the card's
total peak, the training-only peak (total minus idle) and torch's reserved peak. "Fits in 16GB" is judged on the total.

## Commands

```
py -3.12 -m venv .venv
.venv\Scripts\python -m pip install torch torchvision --index-url https://download.pytorch.org/whl/cu128
.venv\Scripts\python -m pip install unsloth sentencepiece protobuf
.venv\Scripts\python -m pip install --no-deps -e W:\.llm_models\spike-phase0\llama.cpp-src\gguf-py   # tag b12686 = 82dd970
hf download unsloth/gemma-4-E2B-it --local-dir W:\.llm_models\spike-phase0\gemma-4-E2B-it
.venv\Scripts\python make_data.py
.venv\Scripts\python train.py --dry-run
.venv\Scripts\python train.py
# S = W:\.llm_models\spike-phase0, C = S\llama.cpp-src, L = %APPDATA%\Agent Orchestrator\llama.cpp
python C\convert_hf_to_gguf.py S\gemma-4-E2B-it --outtype f16 --outfile S\gguf\base-F16.gguf
python C\convert_lora_to_gguf.py S\adapter --base S\gemma-4-E2B-it --outtype f16 --outfile S\gguf\adapter-F16.gguf
python C\convert_hf_to_gguf.py S\merged --outtype f16 --outfile S\gguf\merged-F16.gguf
L\llama-quantize S\gguf\base-F16.gguf S\gguf\base-Q8_0.gguf Q8_0      (same for merged)
L\llama-server -m S\gguf\base-Q8_0.gguf [--lora S\gguf\adapter-F16.gguf] --jinja -ngl 99 -c 4096 --port 8930
python score.py --url http://127.0.0.1:8930 --label <name>
```

## Results (2026-11-29)

**Training** (`out/train-metrics.json`): 200 GSM8K examples, 2 epochs, 50 steps, 16-bit LoRA r8/a8, lr 2e-4.

| Measure | Value |
| --- | --- |
| Idle video memory before training (desktop apps) | 1.68 GB |
| Card total peak (nvidia-smi, 1 s samples) | **11.91 GB** of 16 GB — fits |
| Training-only peak (total − idle) | 10.23 GB |
| torch reserved peak / allocated peak | 9.94 GB / 9.86 GB |
| Training time / whole script (load, train, save adapter + merged) | 149 s / 200 s |
| Loss first steps → last step / mean | ~2.0 → 0.59 / 0.98 |

**Held-out score** (250 GSM8K test questions, temperature 0, thinking off, max 768 tokens):

| Run | Score | Cut off at the token limit |
| --- | --- | --- |
| Base, Q8_0 (before) | 202/250 = 80.8% | 3 |
| Route A: base Q8_0 + `--lora` adapter F16 | 189/250 = 75.6% | 7 |
| Route B: merged, Q8_0 | 196/250 = 78.4% | 7 |
| Route A at F16: base F16 + adapter F16 | 194/250 = 77.6% | 8 |
| Route B at F16: merged F16 | 194/250 = 77.6% | 9 |

- Both routes load. The adapter converts (410 tensors, 23 MB) and llama-server reports it at scale 1.0 with no warnings;
  every route-A reply differs from base. At F16 the two routes give the same score and the same answer on 236/250, so the
  Q8 gap between them (2.8 points) comes from quantising after merging vs. applying an F16 adapter to a Q8 base.
- Training lowered the score (80.8% → 75.6–78.4%) and doubled the cut-off replies: the trained replies are shorter
  (median 556 vs 824 characters), drop the base's markdown steps, and loop on a few questions.
- Cut-off replies exceed the plan's limit of 5 in every trained run.

**Route the app will use: the adapter (`llama-server --lora`).** Ruling of 2026-11-29 by the orchestrating session, which
set aside its own rule ("adapter only if within 1 point of merged") on this evidence: at F16 both routes score the same, so
the adapter is applied correctly; the 2.8-point Q8 gap comes from quantisation and is no larger than the noise measured here;
and the personal layer needs adapters. The drop in score and the cut-off replies are accepted as findings (a cut-off reply
is a wrong answer the model gave, so it counts as wrong).

## For phase 3

1. **Noise floor.** Two numerically equivalent routes (adapter vs merged, both F16) still disagree on 14 of 250 answers
   (5.6%), more than the gate's +1-point threshold. Phase 3 must measure the exam's noise (for example by scoring the live
   build twice, or under small numeric variations) before trusting the gate's numbers, and size the exam to match. The
   thresholds stay settings.
2. **Whose solutions to train on.** Training on the dataset's own written solutions lowered the score (shorter replies,
   repetition loops). This supports the spec's plan to train on the student's own verified, trimmed successes rather
   than on dataset solutions.

**Differed from the spec:** Gemma 4 turn markers are `<|turn>user` / `<|turn>model` (not Gemma 3's `<start_of_turn>`);
the starting loss was about 2, not 13–15; the card's peak was 10.2 GB for training alone (the spec's 8–10 GB) plus 1.7 GB
held by desktop apps; llama.cpp's converter pins transformers 4.57.6 but works with 5.17.0; Unsloth ran natively on
Windows (no WSL); GSM8K's base score is already 80.8%, so it leaves little room to improve.
