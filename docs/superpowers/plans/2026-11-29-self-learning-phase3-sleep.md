# Self-learning phase 3: sleep — implementation plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** turn each day's verified work into at most one new student build each night. A night trains a fresh LoRA on the
student's own verified successes, exams it against the live build on hidden questions, and promotes it only if the gate
passes. Rollback restores the previous build. A Learning page lets Jordan type a maximum time and split it between working
hours and training hours.

**Architecture:**
- **Engine (stdlib).** New stdlib-only `sleep.py` beside `learning.py`. It holds:
  - the sorter, the example set, the dataset builder, the builds store, the exam and gate, the night, and the report.
  - Every outside effect (the trainer, the model call, the clock) is a plain callable, so the tests use a fake trainer and
    need no GPU (spec: "A fake trainer stands in for the real one so the suite runs without a GPU").
- **Trainer (separate environment).** The trainer is a contract with one first implementation, the Unsloth sidecar. It lives
  in `trainer/` and runs with the training environment's Python as a subprocess. The engine never imports torch.
- **Engine entry points.**
  - `orchestrator.py --learn` alternates day (work for working hours) and night (sleep for up to training hours) within the
    maximum time.
  - `--learn-test` runs the three-night A/B/C test with one command.
- **Serving builds.** The live build's adapter is served with `llama-server --lora`, the route Phase 0 chose. The adapter's
  path goes into the server arguments, so it becomes part of the server signature: `llama_compatible` already compares every
  argument, so a new build gets a new server.

**Tech Stack:**
- Python standard library (`sqlite3`, `json`, `random`, `math`, `hashlib`, `subprocess`).
- Training environment, Phase 0's pins: Python 3.12, torch 2.11.0+cu128, Unsloth 2026.11.12, transformers 5.17.0,
  TRL 1.15.0.
- llama.cpp b12686's `convert_lora_to_gguf.py` and gguf-py.
- WPF for the Learning page.

**Spec:** `docs/Self-Learning Small Model Design Spec (Gemma 4 E2B first).md`:
- "Phases" row 3.
- "The sleep step": sorting, the 11 steps, the starting recipe, fold-in, "When something breaks".
- "Graders and the exam": the exam, the gate.
- "Stores and the day and night loop": the example set, builds, night.
- "Where it fits in the app": training runtime, trainer interface, tests, Learning page.

Phase 0 findings: `spikes/phase0-lora/README.md` "For phase 3" (noise floor 5.6%; train on the student's own verified
successes). Jordan's ruling of 2026-11-29: the time UI.

## Phase 3 restated

- **Goal:** the night lane. Sort, train, exam, gate, promote or discard, report. A failed night always leaves the previous
  build live.
- **Done when (spec, verbatim):** "Three-night test: teach A, then B, then C. A stays within 2 points after night three. A
  deliberately bad build is rejected. Rollback restores the previous build."
- **Long run owed:** the real three-night test runs later with one command (`--learn-test`), at the final end-to-end test.
  This phase proves the path with a short smoke run on the GPU.

## Global Constraints

- **Standard library only.** `orchestrator.py`, `learning.py` and `sleep.py` import only the standard library. torch,
  Unsloth and transformers exist only in the training environment, which is called as a subprocess. No new NuGet package.
- **Settings, not constants.** Every number the spec marks proposed (gate points, keep 5 builds, the 20h/4h split) and
  every size this plan picks is a key in `learning.DEFAULTS`, set in `settings.json`.
- **Never send personal data out.** Training data is task text and the student's own replies only. No memory and no
  conversation data go into the example set, and nothing goes to a hosted model in this phase (the teacher pass is phase 4).
- **The exam stays out of reach.** The exam (both halves) is never trained on. The dataset builder refuses any example whose
  fingerprint or normalised text is an exam item. Each night's held-out split is never trained on.
- **A failed night never breaks the live build.** A crash, timeout or out-of-memory error ends the night, keeps the live
  build, and goes in the report. The app always has a loadable student. The build in progress is written into a staging
  folder, and gets its ready marker last.
- **Training memory check.** The sidecar refuses to start when more than `trainer_max_idle_gb` (2.0, Phase 0's ruling) of
  video memory is in use after the student is unloaded. That refusal is a failed night, not a crash. AO's own llama-servers
  that the run did not start are never stopped.
- **`%APPDATA%` writes** happen only through WMI-created processes. Tests use temp folders.
- **Launcher changes:** commit and push to master, then publish. Close AO with `--quit` through WMI.
- **Gates before calling the phase done:** `python -m unittest`, `--self-test`, `--ui-smoke`.

**Stop and ask if:** a download is needed (see Downloads); the noise calibration shows the exam cannot resolve the gate's
1-point rule at any affordable size (Decision 4); or training or the adapter export fails on this machine.

## Downloads and local copies (need Jordan's approval)

1. **General-ability set.** The gate's rule 3 needs one ("A general-ability set detects damage outside the trained
   families"). Proposed: **MMLU-Pro** test split, `TIGER-Lab/MMLU-Pro`, MIT licence, about 12,000 multiple-choice questions
   in about 4 MB of parquet. A fixed sample of 300 (seed 0) becomes the general set. It is never trained on and never
   queued as tasks.
   - Without a download, the fallback is the general set drawn from a held-out family that is never trained. This is
     weaker: it measures damage only on that family.
2. **Training environment in the app** ("An optional download in the same place: a separate Python environment with PyTorch
   and Unsloth").
   - The Learning page gets an "Install training runtime" button. It creates `<learning>\trainer-env` (Python 3.12 venv)
     and pip-installs Phase 0's pins: about 3.5 GB, mostly torch cu128. It also fetches `convert_lora_to_gguf.py` and gguf-py
     at llama.cpp tag b12686 (under 2 MB, MIT).
   - Building the button is not a download. Clicking it is, so I will click it only with Jordan's OK. Development and the
     smoke run use Phase 0's existing environment (`spikes/phase0-lora/.venv` and the llama.cpp clone in
     `W:\.llm_models\spike-phase0\llama.cpp-src`) through the `trainer_python` and `trainer_llama_cpp` settings.
3. **Local copy, no download.** `W:\.llm_models\spike-phase0\gemma-4-E2B-it` (about 10 GB of full-precision weights) is
   copied to `W:\.llm_models\gemma-4-E2B-it`, so the student profile's new `weights_path` does not point into the spike
   folder.

## Decisions (mine, for your review)

1. **Jordan's time setting** (replaces the fixed 20h/4h). Three settings: `max_hours` (24), `work_hours` (20) and
   `sleep_hours`, which is always `max_hours − work_hours` and is derived on save, never stored on its own.
   - The Learning page has a "Maximum time" box (hours; Jordan types any value from 1 to 168) and a working-hours slider
     plus box from 0 to the maximum. Training hours shows the remainder.
   - When the maximum changes, the split keeps its proportion. With the defaults, 24 gives 20/4, and changing it to 12
     gives 10/2.
   - `--learn` runs cycles of work then sleep until `max_hours` has passed, or STOP. A night that finishes early resumes
     work. A night that would run past `sleep_hours` is stopped at its next step boundary, and keeps the live build.
   - Proposed meaning (for review): the maximum is per run of `--learn`. Daily scheduling is phase 5.
2. **When to sleep.** At the end of the working hours, or earlier once `sleep_min_examples` (200) new verified examples
   exist, whichever comes first. With fewer than `train_min_examples` (50), the night skips training, sorts and reports
   only, and resumes work.
3. **Sorting the log** (spec table) needs no model in this phase.
   - **Verified success:** the student's passing reply, which is already the shortest working path for single-turn tasks.
     The trim keeps the reply as given, and code tasks keep only the passing code block in a fenced reply. It goes to the
     example set.
   - **Failed then fixed:** the failing reply and the later passing reply of the same fingerprint become a skill-note row
     in `skill_notes.jsonl`. Phase 4 or 5 turns notes into text.
   - **Failed, never fixed** (parked by the ledger): `parked.jsonl` for phase 4's teacher.
   - **Everything else:** left in the log.
4. **The exam and the gate.**
   - Each family's exam is a fixed sample of its hidden half (`exam_hidden_sample` 200, seed `exam_seed`) and its visible
     half (`exam_visible_sample` 100), plus the general set (300). The same questions run every night.
   - Live and candidate are both scored at temperature 0 on the same questions. The spec's four rules apply, with the
     thresholds as settings (`gate_min_gain` 1, `gate_family_drop` 2, `gate_general_drop` 1, `gate_gap_widen` 3).
   - **Added because of Phase 0's noise finding:** rule 1 also needs a one-sided sign test on the paired hidden answers
     (questions the candidate got right and the live build got wrong, against the reverse), at p < `gate_p` (0.05).
   - `--learn-calibrate` scores the live build twice, with the server restarted in between, and reports the disagreement
     rate. If it is above the 1-point rule's resolution at the chosen sample size, I stop and ask.
   - About 1,200 questions per side take roughly 40–60 minutes on E2B. That fits inside a 4-hour night with training
     (about 3–10 minutes).
5. **Dataset build.**
   - New verified examples are capped at `train_cap` (2000) and sampled evenly across families.
   - They are mixed with older examples (`replay_fraction` 0.3, earlier nights) and anchor examples (`anchor_fraction` 0.1).
     Anchors are the base student's own verified successes from its first day, kept forever.
   - `heldout_fraction` (0.1) of each night's new examples is held out and never trained on. It feeds the report's train
     and held-out loss.
   - Output is JSONL `{"messages": [user, assistant]}` in the profile's chat template. The sidecar trains on responses only,
     with Phase 0's markers.
6. **Builds.**
   - Builds live in `<learning>\builds\<student>\<build_id>\`: `adapter.gguf`, `manifest.json` (base file hash, example-set
     version, recipe, exam scores, date, parent build), `train.log`, and `READY` written last.
   - `live.json` names the live build: null means the base GGUF alone.
   - Promote rewrites `live.json` atomically and keeps the newest `keep_builds` (5), always keeping the live build and its
     parent.
   - Rollback sets `live.json` to the live build's parent, or to a named build.
   - `student_role` serves the live adapter with `--lora <adapter.gguf>`, which replaces Phase 1's "base only" refusal. A
     build without READY is never loaded.
7. **Trainer contract.** `train(profile: dict, dataset: Path, out: Path, log: Path) -> dict`. Inputs are the student
   profile and the dataset file; outputs are `out/adapter.gguf`, `out/train.json` (the metrics) and the log.
   - `trainer/unsloth_sidecar.py` is the first implementation. It trains a fresh LoRA from the frozen base with the profile's
     recipe (Phase 0's train.py, cut down to the contract), then converts it with `convert_lora_to_gguf.py --outtype f16`.
   - `FakeTrainer` writes a stub adapter, so the tests need no GPU.
   - A rented-GPU trainer can implement the same contract later (phase 6).
8. **The night's knowledge-base tidy (spec step 10).**
   - Claims older than `claim_expiry_days` (90) that came from feeds are deleted.
   - Page claims keep only their newest version, which is "newer reports replace older".
   - Cross-site duplicate merging is left to phase 5, which owns grouping.
9. **The deliberately bad build (Done when).** `--learn-test` trains one extra build on the same night-A data, with every
   answer replaced by a wrong one (a different number, a wrong option, or code with its function body replaced by `pass`).
   The gate must reject it.
10. **The night report** is `<learning>\reports\night-<date>-<n>.json` plus a short `.md`. It holds:
    - pile counts;
    - train size and loss;
    - per-family hidden and visible scores for live and candidate, the general score, the gap, and the sign-test p;
    - the gate verdict per rule;
    - promoted or discarded, rollbacks, and errors.

    The 12-hour report is phase 5.

## Review Focus

1. **Training crashes, runs out of memory or times out mid-night.** The live build is unchanged, the staging folder is
   left for diagnosis without READY, the report says so, and work resumes. Tests:
   `test_trainer_crash_keeps_live_build`, `test_partial_build_without_ready_is_never_loaded`.
2. **An exam item leaks into training** (through the backlog, a repeat, or replay). The builder refuses it, and a test pins
   it. Test: `test_exam_items_never_in_dataset`.
3. **Rollback when the parent build was pruned, or when there is no parent.** Rolling back to "base" (null) is allowed, and
   pruning never deletes the live build or its parent. Test: `test_prune_keeps_live_and_parent`.
4. **Jordan types a maximum below the working hours, 0, a negative number or text.** The page refuses it inline. The engine
   clamps `work_hours` to `[0, max_hours]`, and treats a non-number as the default. Tests: launcher self-test and
   `test_time_split_clamps`.
5. **The sleep window ends mid-exam.** The night stops at the next step boundary, keeps the live build, and reports "out of
   time". Test: `test_night_out_of_time_keeps_live`.

---

### Task 1: settings, time split, profile

**Files:**
- Modify `learning.py`:
  - DEFAULTS keys: `max_hours` 24, `work_hours` 20, `sleep_min_examples` 200, `train_min_examples` 50, `train_cap` 2000,
    `replay_fraction` 0.3, `anchor_fraction` 0.1, `heldout_fraction` 0.1.
  - Exam: `exam_hidden_sample` 200, `exam_visible_sample` 100, `general_sample` 300.
  - Gate: `gate_min_gain` 1, `gate_family_drop` 2, `gate_general_drop` 1, `gate_gap_widen` 3, `gate_p` 0.05.
  - Builds and trainer: `keep_builds` 5, `claim_expiry_days` 90, `trainer_python` "", `trainer_llama_cpp` "",
    `trainer_max_idle_gb` 2.0, `trainer_timeout_minutes` 60.
  - Profile gains `weights_path` `W:\.llm_models\gemma-4-E2B-it`.
- Modify `test_learning.py`.

**Interfaces (Produces):** `time_split(settings) -> (max_h, work_h, sleep_h)`, which clamps.

- [ ] **Steps:**
  1. Tests: `test_time_split_clamps` and `test_defaults_give_20_4`. Run them and expect them to fail.
  2. Implement.
  3. `python -m unittest test_learning` → OK.
  4. Commit and push.

### Task 2: sorter, example set, dataset builder

**Files:** Create `sleep.py`, `test_sleep.py`.

**Interfaces (Produces):**
- `sort_log(folder, since: float) -> dict`: the pile counts. It writes examples, `skill_notes.jsonl` and `parked.jsonl`.
- `class Examples(folder)` over `examples.db`: `add(fingerprint, family, prompt, reply, grader, source, night)`,
  `version()`, `new_since(night)`, `older(before_night)`, `anchors()`.
- `build_dataset(folder, night, settings, rng) -> (train_path, heldout_path, stats)`. It raises if any row's fingerprint or
  normalised prompt is in `exam/*/*.jsonl` or the general set.

- [ ] **Steps:**
  1. Tests: `test_sort_piles`, `test_failed_then_fixed_is_a_skill_note`, `test_exam_items_never_in_dataset`,
     `test_dataset_mix_cap_and_heldout`, `test_dataset_messages_format`. Run them and expect them to fail.
  2. Implement.
  3. Tests OK.
  4. Commit and push.

### Task 3: trainer contract, the Unsloth sidecar, the fake trainer

**Files:** Create `trainer/unsloth_sidecar.py` (runs only in the training environment) and `trainer/README.md`. Modify
`sleep.py` (`run_trainer(settings, profile, dataset, out, log) -> dict`, the subprocess with timeout and the memory check;
`FakeTrainer`) and `test_sleep.py`.

- [ ] **Steps:**
  1. Tests (fake, then a subprocess-level fake script):
     - `test_trainer_contract_outputs`
     - `test_trainer_crash_keeps_live_build`
     - `test_trainer_refused_on_busy_gpu_is_failed_night`

     Run them and expect them to fail.
  2. Implement.
  3. Tests OK.
  4. **Real check:** on the GPU, the sidecar trains on 50 examples for 1 epoch, and the converted adapter loads in
     llama-server with `--lora`. Record the time and peak memory.
  5. Commit and push.

### Task 4: builds, live pointer, rollback, serving the live adapter

**Files:** Modify `sleep.py` (`Builds(folder, student)`: `stage()`, `ready(build)`, `live()`, `promote(id)`,
`rollback(to=None)`, `prune(keep)`, `list()`), `learning.py` (`student_role` adds `--lora` for a READY live build), and the
tests.

- [ ] **Steps:**
  1. Tests: `test_promote_and_rollback`, `test_prune_keeps_live_and_parent`,
     `test_partial_build_without_ready_is_never_loaded`, `test_student_role_serves_live_adapter`. Run them and expect them to
     fail.
  2. Implement.
  3. Tests OK.
  4. Commit and push.

### Task 5: exam, gate, noise calibration

**Files:** Modify `sleep.py` (`exam_set(folder, settings) -> dict`, the fixed samples; `run_exam(ask, items, run_check)
-> dict`, per-item results; `gate(live, cand, settings) -> dict`, per rule plus the sign test), `learning.py` (the general
set importer for MMLU-Pro, once approved), `orchestrator.py` (`--learn-calibrate FOLDER`), and the tests.

- [ ] **Steps:**
  1. Tests: `test_gate_each_rule`, `test_sign_test_blocks_noise_gain`, `test_exam_sample_is_fixed_across_nights`,
     `test_general_set_never_queued`. Run them and expect them to fail.
  2. Implement.
  3. Tests OK.
  4. Commit and push.

### Task 6: the night and the day/night loop

**Files:** Modify `sleep.py` (`run_night(folder, deps, settings, clock) -> report`, which runs the spec's steps 1–3 and 5–11;
step 4 is phase 4), `orchestrator.py` (`run_learn` alternates `run_day` and `run_night` under `time_split`; unloads the
student before training and loads the new live build after), and the tests.

- [ ] **Steps:**
  1. Tests:
     - `test_night_promotes_good_build_and_reports`
     - `test_night_discards_failing_build`
     - `test_night_out_of_time_keeps_live`
     - `test_too_few_examples_skips_training`
     - `test_day_night_cycle_respects_max_hours`
     - `test_kb_tidy_expires_old_claims`

     All use the fake trainer and a fake ask. Run them and expect them to fail.
  2. Implement.
  3. Tests OK.
  4. Commit and push.

### Task 7: the three-night test command

**Files:** Modify `orchestrator.py` (`--learn-test FOLDER [--families gsm8k,bbh,mbpp]`), `sleep.py`
(`three_night_test(...) -> verdict`), and the tests.

**Behaviour:**
1. Night 0 calibrates and scores the base.
2. Each of nights A, B and C works only its family for `work_hours`, then sleeps.
3. After night C, A's hidden score must be within 2 points of its score after night A.
4. The bad build trained on corrupted night-A data must be rejected.
5. Rollback must restore the previous build: `live.json` and a re-scored exam sample equal to the earlier scores.

The command prints PASS or FAIL per condition, writes `three-night-test.json`, and exits 0 or 1.

- [ ] **Steps:**
  1. Test with the fake trainer: `test_three_night_test_verdicts` (a pass case and each failure case). Run it and expect it
     to fail.
  2. Implement.
  3. Tests OK.
  4. **Smoke run on the GPU,** short settings: `work_hours` 0.05 per night, `train_cap` 100, 1 epoch, exam samples of 30
     per family, general 30. Expected: it runs end to end, each condition prints a verdict, and the student is unloaded at
     the end. Verdicts on small samples are not the Done-when; the real run is owed.
  5. Commit and push.

### Task 8: the Learning page

**Files:** Create `MainWindow.LearningPage.cs`. Modify the sidebar (Learning, after Knowledge), the smoke tags,
`LauncherLogic.cs` (start info for `--learn`, `--learn-test`, and builds and rollback through a `python sleep.py <folder>
builds|rollback [id]|report` CLI), `App.xaml.cs` (self-test), and `MainWindow.xaml.cs` (`--ui-smoke` opens the page).

**Page:**
- **Time:** a "Maximum time" hours box; a working-hours slider and box; a training-hours readout (the rest); inline
  validation.
- **Run:** Start and Stop (Stop writes the STOP file), with a line saying it uses the GPU and that chat may load other
  models.
- **Builds:** each build with date, scores, gate verdict and a live marker; "Roll back to this" on any READY build.
- **Last night's report:** the summary.
- **Training runtime:** its status, plus the Install button, which is wired up but used only with approval.

- [ ] **Steps:**
  1. Self-tests: `TimeSplit` (Review Focus 4) and the CLI arguments. Build, run them and expect them to fail.
  2. Implement.
  3. `--self-test` and `--ui-smoke` → 0.
  4. Commit and push.
  5. Publish.

### Task 9: gates and checkpoint

- [ ] Run `python -m unittest`, `--self-test` and `--ui-smoke`. Get a fresh review (spec plus diff). Make the fix round.
  Record the results and the owed long run in this plan. Report.

## Rulings and build notes (2026-11-29)

- **Plan approved.** Decision 1 (the time setting) is approved: the maximum applies per `--learn` run, and scheduling is
  phase 5.
- **Sign test (Decision 4): an added rule on top of the spec's gate, not a replacement.** It is a setting, `gate_p`
  (default 0.05). With `gate_p` null, the gate is exactly the spec's four rules, including the plain 1-point rule. The
  orchestrating session is telling Jordan about it.
- **General-ability set: the fallback until Jordan answers on MMLU-Pro.** The BBH tasks in `general_bbh_tasks`
  (date_understanding, navigate, snarks) form the general set. Their items are never trained on: the dataset builder
  refuses them, as it refuses exam items. This is weaker than a separate general set, because it only measures damage
  inside BBH-style reasoning. It gets replaced once a download is approved.
- **Training environment:** Phase 0's environment, through `trainer_python` and `trainer_llama_cpp`, until Jordan OKs
  "Install training runtime".
- **Base weights** were copied locally (no download) to `W:\.llm_models\gemma-4-E2B-it` (9.6 GB). The profile default
  gains `weights_path`. A profile written before this has no `weights_path`, and the trainer falls back to the default.
- **Module split, so tasks can be built in parallel** (it replaces "all in `sleep.py`"):
  - `sleep.py`: sorter, example set, dataset builder (Task 2), plus the night and the three-night test (Tasks 6–7).
  - `training.py`: trainer contract, `run_trainer`, `FakeTrainer` (Task 3). `trainer/unsloth_sidecar.py` runs only in the
    training environment.
  - `builds.py`: builds store, live pointer, rollback, and its CLI (Task 4).
  - `exam.py`: exam samples, scoring, gate, sign test (Task 5).
- **Publish:** on hold until Jordan OKs closing his running app. The queued publish includes 5c06bc3.

## Smoke run results (2026-11-29)

Environment: the in-app training runtime, installed by `trainer/install_runtime.py` through a WMI-created process into
`%APPDATA%\Agent Orchestrator\learning\trainer-env` (Python 3.12, torch 2.11.0+cu128, Unsloth 2026.11.12, llama.cpp
b12686 converter). The scratch learning folder is `Y:\Programs\learn-scratch\learning`. MMLU-Pro is the general set
(12,032 rows, 9.6 MB as JSON from the datasets-server API, not the 4 MB parquet estimate).

**Calibration (`--learn-calibrate`), base scored twice with a fresh server:** 1 disagreement in 120 items (0.83%). The
minimum detectable gain is 2.1 points at n=120, and the 1-point rule needs about 516 hidden questions. The default exam
is 200 per family × 3 = 600, so it fits the night budget, and there is no stop-and-ask. The live-versus-trained pair
could not be measured, because no build was promoted in the smoke run (below). It is owed with the long run.

**`--learn-test` (tiny settings: 6-minute days, 30/15/30 exam samples, 1 epoch):**

| Run | Result |
| --- | --- |
| First run | Exposed two real faults, both fixed in bad1b56. **(1)** The installer missed llama.cpp's `conversion/` package, so `convert_lora_to_gguf.py` failed. **(2)** The trainer's memory check refused at 2.3 GB right after the exam server stopped. It now waits up to `trainer_idle_wait_seconds` (60). The runtime was repaired by re-running the fixed installer. |
| Second run | All three nights trained, exported, loaded with `--lora`, examined and gated. All were discarded by the sign test at this small sample size. **forget: PASS** (GSM8K 93.3 → 93.3). **bad_build: PASS** (rejected by the sign test only: on these 30-item samples it scored 3.3 points higher on the hidden set and 13.3 higher on the general set, which is noise at this size). **rollback: FAIL, "no promoted build to roll back"**, because nothing was promoted on the tiny exam. Rollback is covered by unit tests and is owed with the real run. |

**Findings:**
- Trained candidates often run into the 1,024-token reply limit (looping), which slows their exams. This is Phase 0's
  finding again.
- On the tiny sample the bad build passed every spec rule. Only the added sign test (gate_p 0.05) rejected it. This
  supports keeping the sign test on, and running the real-size exam before trusting promotions.

**Owed with the final end-to-end test:** the real three-night test (`--learn-test` with default sizes, after
`--learn-calibrate`), including rollback of a promoted build and the live-versus-trained calibration pair.

## Approval (2026-11-29)

Phase 3 was approved as built. It was published as c01bef6, built from c2fc2e0.

**Owed, not blocking:**
- The real-size three-night run. Jordan plans a test of about 6 hours later.
- A live rollback check.
- The live-versus-trained calibration pair.

**Test hermeticity:** the suite was run with a model loaded on port 8899, both normally and instrumented to log every
localhost connection and every real call to the llama registry and stop helpers. 597 tests passed both ways, and no test
reached the real server. The earlier failure and hang under load was not reproducible. The one real leak (the context
tests' `/props` lookup) was fixed in 9e532e4.
