# Self-learning phase 0: the LoRA spike (throwaway) — implementation plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** by hand, train one LoRA on Gemma 4 E2B on this PC from about 200 problem-set examples, load it in llama-server
both as an adapter (`--lora`) and as a merged GGUF, and write down peak GPU memory, training time, which route works and the
held-out score before and after.

**Architecture:** a throwaway folder `spikes/phase0-lora/` outside the app's source (publish.ps1 builds only the launcher
project, so nothing here ships). Its own Python 3.12 venv holds PyTorch + Unsloth; models and outputs live under
`W:\.llm_models\spike-phase0\`. llama.cpp's Python conversion scripts come from a source checkout at the exact commit of the
app's llama-server (82dd97047), and the app's own `llama-server.exe` / `llama-quantize.exe` serve and quantise. A stdlib
scorer talks to llama-server's OpenAI endpoint. `orchestrator.py` and the launcher are not touched.

**Tech Stack:** Python 3.12.10 (`py -3.12`), PyTorch CUDA 12.8+ wheels (the RTX 5080 is Blackwell, sm_120), Unsloth, TRL,
llama.cpp b12686 (commit 82dd97047) at `%APPDATA%\Agent Orchestrator\llama.cpp\`.

**Spec:** `docs/Self-Learning Small Model Design Spec (Gemma 4 E2B first).md`, "Phases" row 0, "Serving a build",
"Starting recipe for Gemma 4 E2B", Risks rows 1, 2 and 6.

## Phase 0 restated

- **Goal:** settle the two unknowns that decide later phases: how llama-server loads a Gemma 4 E2B build (adapter or merged),
  and how much GPU memory and time LoRA training takes on this 16GB card.
- **Done when (spec, verbatim):** "Training fits in 16GB, with peak memory and time written down. At least one loading route
  changes the held-out score. The route the app will use is recorded."

## Global Constraints

- Spike code is throwaway: everything lives in `spikes/phase0-lora/`, the README's first line says SPIKE, nothing imports it.
- `orchestrator.py` stays standard-library only and is not modified. The heavy stack lives only in `spikes/phase0-lora/.venv`.
- Nothing downloads until the user approves the download list in Task 1 (names, sources and sizes stated there).
- Recipe values are command-line options whose defaults are the spec's: rank 8, alpha 8, learning rate 2e-4, language layers
  on, vision layers off, the `gemma-4` chat template, training on responses only. Weights id `unsloth/gemma-4-E2B-it`.
- No hosted model is called in phase 0. No memory, conversation or personal data is used anywhere.
- Never stop a process this spike did not start (in particular the app's own llama-server); stop our servers by pid.
- Commit only `spikes/phase0-lora/*` (scripts, README, pinned requirements), the `.gitignore` lines and this plan. Never
  App.xaml.cs, requests.txt, voices/, or the spec (the user's untracked file). Commits go to master (standing instruction);
  no push until the user says so.
- Before reporting phase 0 done: `python -m unittest` (repo root) and the launcher's `--self-test` both pass, unchanged.

**Stop and ask the user (do not work around) if:** Unsloth will not install or train natively on Windows (the spec's WSL
fallback is not installed here); training runs out of memory with the spec's recipe (switching to 4-bit or a smaller
sequence length changes the measurement); neither loading route loads; or GSM8K is not the problem set the user wants.

## Decisions (mine, for your review)

1. **Problem set: GSM8K** (`openai/gsm8k`, config `main`, MIT licence, recorded). It is the spec's proposed first family
   (arithmetic and logic) and has a numeric answer key, so grading is exact. 200 training examples from its train split,
   a held-out set of 250 from its test split (the test split is never trained on), seed 0. 250 keeps one question at 0.4
   points, so a few points of change is visible above noise.
2. **Training format:** user turn = the question; assistant turn = GSM8K's worked solution with its `<<…>>` calculator
   annotations removed and `#### N` rewritten as `The answer is N.` Thinking is off in training and in every scored run.
3. **Three scored runs, same quantisation (Q8_0), same settings** (temperature 0, max 768 tokens, thinking off):
   base alone (the "before"), base + adapter via `--lora` (route A), merged build (route B).
4. **Base GGUF is converted from the same safetensors the LoRA trains on**, not downloaded separately, so the adapter's
   tensor names and shapes match the base exactly.
5. **Peak memory** is recorded two ways: `torch.cuda.max_memory_reserved()` (the trainer's own peak) and a 1-second
   `nvidia-smi` sample over the whole run minus the idle baseline taken just before (what the card actually held).
6. **Training size:** 2 epochs, batch 2, gradient accumulation 4 (50 optimiser steps), max sequence 1024, 16-bit LoRA
   (`load_in_4bit=False`, as the spec's 8 to 10GB figure assumes). All are options.

## Review Focus

1. **VRAM already in use** (the app's llama-server, image models) → the spike refuses to train while more than 1GB is in use
   at start and tells the user to unload; the reported peak is never inflated by someone else's model.
2. **Template mismatch** between training (Unsloth's `gemma-4` template) and llama-server (the GGUF's embedded template
   with `--jinja`) → scores would move for the wrong reason; Task 4 compares the rendered prompt of one item from both.
3. **The grader misreading answers**: commas (`1,200`), dollar signs, decimals (`3.50` vs `3.5`), negatives, a trailing
   period → pinned by `score.py --self-check`.
4. **An adapter that loads but does nothing** (tensor names not matched, warning only) → the server log is checked for the
   adapter being applied, and route A must differ from base on at least one held-out answer before its score counts.
5. **Answers cut off** (thinking left on, or long output) → every run reports how many replies hit the token limit; more
   than 5 is a failed run, not a score.

---

### Task 1: environment and data

**Files:**
- Create: `spikes/phase0-lora/README.md` (first line: `# SPIKE — self-learning phase 0. Throwaway; not app code.`)
- Create: `spikes/phase0-lora/make_data.py`
- Create: `spikes/phase0-lora/requirements.txt` (written from `pip freeze` after the install works)
- Modify: `.gitignore` — add `spikes/**/.venv/` and `spikes/**/out/`

**Interfaces:**
- Produces: `spikes/phase0-lora/out/train.jsonl` (200 rows) and `out/heldout.jsonl` (250 rows), each row
  `{"question": str, "solution": str, "answer": str}`; `out/data.json` `{"source": "openai/gsm8k main", "licence": "MIT",
  "seed": 0, "train_ids": [...], "heldout_ids": [...]}`.

- [ ] **Step 1: Ask the user to approve the downloads** (nothing before this):
  - PyTorch CUDA 12.8 wheels + Unsloth, TRL, transformers, datasets and their dependencies from pypi.org /
    download.pytorch.org, about 4–5GB, into `spikes/phase0-lora/.venv`.
  - `unsloth/gemma-4-E2B-it` safetensors from Hugging Face, about 10GB, into `W:\.llm_models\spike-phase0\gemma-4-E2B-it`.
  - llama.cpp source at commit 82dd97047 from github.com/ggml-org/llama.cpp (shallow, about 100MB), into
    `W:\.llm_models\spike-phase0\llama.cpp-src`, for `convert_hf_to_gguf.py`, `convert_lora_to_gguf.py` and `gguf-py`.
  - GSM8K from Hugging Face, about 5MB.
- [ ] **Step 2: Create the venv and install**
  Run: `py -3.12 -m venv spikes/phase0-lora/.venv`, then the pinned installs (torch from the cu128 index, then `unsloth`,
  then `gguf-py` editable from the llama.cpp checkout and that checkout's conversion requirements).
  Expected: `.venv\Scripts\python -c "import torch;print(torch.cuda.is_available(), torch.cuda.get_device_capability())"`
  prints `True (12, 0)`, and `import unsloth` succeeds. If either fails after one fix attempt: stop and ask.
- [ ] **Step 3: Write `make_data.py`** — loads GSM8K, takes 200 train rows and 250 test rows with `random.Random(0)`,
  strips `<<…>>`, splits the `#### N` answer off into `answer`, writes the three files above. `--self-check` asserts on one
  hard-coded GSM8K row that the annotation is gone and `answer` is the bare number.
- [ ] **Step 4: Run it**
  Run: `.venv\Scripts\python make_data.py --self-check` then `.venv\Scripts\python make_data.py`
  Expected: `train 200, heldout 250`, and no question appears in both files.
- [ ] **Step 5: Freeze and commit**
  Run: `pip freeze > requirements.txt`; commit README, make_data.py, requirements.txt, .gitignore:
  "Spike (phase 0): training environment and GSM8K split".

### Task 2: the scorer

**Files:**
- Create: `spikes/phase0-lora/score.py` (stdlib only: `urllib`, `json`, `re`)

**Interfaces:**
- Consumes: `out/heldout.jsonl` from Task 1.
- Produces: `python score.py --url http://127.0.0.1:<port> --data out/heldout.jsonl --label <name>` writing
  `out/score-<label>.json` `{"label", "correct", "total", "percent", "truncated", "answers": [{"id", "got", "want", "ok"}]}`
  and printing `<label>: <correct>/<total> = <percent>% (truncated <n>)`. `extract_answer(text: str) -> str | None`.

- [ ] **Step 1: Write `--self-check` first**, asserting:
  `extract_answer("The answer is 1,200.") == "1200"`, `extract_answer("so $3.50 total. The answer is $3.50") == "3.5"`,
  `extract_answer("The answer is -4") == "-4"`, `extract_answer("12 apples, then 7. The answer is 7.") == "7"`,
  `extract_answer("no number here") is None`, and that a reply without "The answer is" falls back to its last number.
- [ ] **Step 2: Run it** — `python score.py --self-check` fails (function missing).
- [ ] **Step 3: Implement** `extract_answer` (normalise commas, `$`, trailing `.0`/zeros) and the scoring loop: one POST
  per item to `/v1/chat/completions` with `temperature 0`, `max_tokens 768`,
  `chat_template_kwargs {"enable_thinking": false}`; `finish_reason == "length"` counts as truncated.
- [ ] **Step 4: Run it** — `python score.py --self-check` prints `ok`.
- [ ] **Step 5: Commit** "Spike (phase 0): held-out scorer".

### Task 3: train the LoRA

**Files:**
- Create: `spikes/phase0-lora/train.py`

**Interfaces:**
- Consumes: `out/train.jsonl`; the weights at `W:\.llm_models\spike-phase0\gemma-4-E2B-it`.
- Produces: `W:\.llm_models\spike-phase0\adapter\` (PEFT adapter), `W:\.llm_models\spike-phase0\merged\` (merged 16-bit
  safetensors via `save_pretrained_merged(..., save_method="merged_16bit")`), and `out/train-metrics.json`
  `{"seconds_training", "seconds_total", "torch_peak_reserved_gb", "torch_peak_allocated_gb", "smi_idle_gb",
  "smi_peak_gb", "final_loss", "recipe": {...all options...}, "versions": {"torch", "unsloth", "transformers"}}`.

- [ ] **Step 1: Write `train.py`** with options `--rank 8 --alpha 8 --lr 2e-4 --epochs 2 --batch 2 --grad-accum 4
  --max-seq 1024 --load-in-4bit false` (spec defaults), following Unsloth's Gemma 4 guide: `FastModel.from_pretrained`,
  `get_peft_model(finetune_language_layers=True, finetune_vision_layers=False, …)`, `get_chat_template(tokenizer,
  "gemma-4")`, `SFTTrainer`, `train_on_responses_only`. It refuses to start when `nvidia-smi` shows more than 1GB in use
  (Review Focus 1), starts an `nvidia-smi --query-gpu=memory.used -lms 1000` subprocess for the run and stops it by pid.
  `--dry-run` loads the model, renders one example through the template, prints it and the masked label count, and exits.
- [ ] **Step 2: Dry run**
  Run: `.venv\Scripts\python train.py --dry-run`
  Expected: the rendered example shows the user and model turns of the `gemma-4` template, and labels are masked on the
  user turn (non-zero, fewer than the total tokens).
- [ ] **Step 3: Train**
  Run: `.venv\Scripts\python train.py` (in the background; it reports when done)
  Expected: 50 steps complete; `out/train-metrics.json` exists with `smi_peak_gb` below 16; adapter and merged folders
  exist. Loss in the 13–15 range at the start is normal for E2B (spec). Out of memory → stop and ask.
- [ ] **Step 4: Commit** train.py: "Spike (phase 0): Unsloth LoRA training on Gemma 4 E2B".

### Task 4: convert, load both ways, score

**Files:**
- Modify: `spikes/phase0-lora/README.md` — the exact commands below, and the results table.

**Interfaces:**
- Consumes: Task 3's folders, Task 2's `score.py`, the app's `llama-server.exe` and `llama-quantize.exe`.
- Produces: `W:\.llm_models\spike-phase0\gguf\base-Q8_0.gguf`, `adapter-F16.gguf`, `merged-Q8_0.gguf`, and three
  `out/score-*.json` files.

- [ ] **Step 1: Convert**
  `convert_hf_to_gguf.py <gemma-4-E2B-it> --outtype f16` → `base-F16.gguf`, then `llama-quantize` → `base-Q8_0.gguf`;
  `convert_lora_to_gguf.py <adapter> --base <gemma-4-E2B-it>` → `adapter-F16.gguf`;
  `convert_hf_to_gguf.py <merged> --outtype f16` then quantize → `merged-Q8_0.gguf`.
  Expected: three files. A failed adapter conversion is a finding (route A fails), recorded with its error, not a stop.
- [ ] **Step 2: Check the template** (Review Focus 2): start `llama-server -m base-Q8_0.gguf --jinja -ngl 99 --port 8930`,
  POST one held-out question to `/apply-template`, compare with the dry run's rendering. Different turn markers → stop
  and ask.
- [ ] **Step 3: Score "before"** — `python score.py --url http://127.0.0.1:8930 --label base`; stop that server by pid.
- [ ] **Step 4: Score route A** — `llama-server -m base-Q8_0.gguf --lora adapter-F16.gguf --jinja -ngl 99 --port 8931`;
  confirm the log reports the adapter applied with no unmatched-tensor warnings; `score.py --label lora`; at least one
  answer must differ from `base` (Review Focus 4); stop by pid.
- [ ] **Step 5: Score route B** — `llama-server -m merged-Q8_0.gguf --jinja -ngl 99 --port 8932`; `score.py --label merged`;
  stop by pid.
- [ ] **Step 6: Record** in the README: peak memory (both measures), training time, the three scores with truncation
  counts, which routes loaded, and the route the app will use: route A if it loads and its score is within 1 point of
  route B (the personal layer needs adapters, spec "The personal layer"), otherwise route B. Commit:
  "Spike (phase 0): results — <route> for Gemma 4 E2B".

### Task 5: gates and report

- [ ] **Step 1:** `python -m unittest` at the repo root — all pass (orchestrator.py untouched, so any failure is
  pre-existing and is reported, not fixed here).
- [ ] **Step 2:** `dotnet build launcher/AgentOrchestrator` then
  `"launcher/AgentOrchestrator/bin/Debug/net8.0-windows/Agent Orchestrator.exe" --self-test` — exit 0.
- [ ] **Step 3: Report** to the user: peak GPU memory, training time, which loading route works, the held-out score
  before and after (per route), and every way the machine differed from the spec's assumptions (for example the 8–10GB
  figure, adapter support, Windows install friction). Ask whether the spec should be updated with the chosen route.
- [ ] **Step 4:** Ask before deleting `W:\.llm_models\spike-phase0\` (about 30GB): the base weights and converted GGUFs are
  reusable in phase 3.
