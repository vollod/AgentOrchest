# Self-learning phase 4: teacher — implementation plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** a hosted teacher, DeepSeek V4.1 Flash 1017 at first, solves the student's parked failures at night inside a
spend cap. Only task text is sent. Each answer is verified with the same outside check the student faced, and verified
answers become training examples and exam questions with their provenance recorded. Swapping the teacher is a profile
change.

**Architecture:**
- New stdlib-only module `teacher.py` holds:
  - the teacher profile;
  - the request builder (task text only) with a privacy guard;
  - the spend ledger and the night budget;
  - the teacher pass (send, verify, keep).
- The model call is a plain callable, so the tests use a fake teacher and send nothing out.
- `sleep.run_night` gains step 4 between sorting and the dataset.
- `orchestrator.py` builds the real call from the profile through the existing `ApiClient`. The key comes from the env
  var the profile names (`api_key_env`), which the launcher's existing key store sets.
- The Learning page gains a Teacher section.

**Spec:** `docs/Self-Learning Small Model Design Spec (Gemma 4 E2B first).md`:
- "Phases" row 4: "The DeepSeek teacher profile, parked failures to verified examples, the night budget, provenance on
  every example." Done when: "Swapping the teacher profile needs no code change. No teacher request contains memory
  text."
- "Models and roles" (teacher row, teacher profile).
- "The sleep step" step 4: "Teacher pass, if enabled and inside the night's budget: send parked failures as task text
  only, get worked solutions, verify each with tools, and keep the ones that pass."
- Sorting row "Failed, never fixed: Parked for the teacher. A verified answer becomes an example and an exam question."
- Graders: "A stronger model … Only together with a rank 1 to 3 check."
- Constraints: provider terms, privacy.
- Always-on: "Hosted teacher. Requests carry task text only. A test asserts that no memory text appears in any teacher
  request." Budgets: "teacher spend per night".
- Where it fits: "Add `teacher` and `senior` kinds. They are never offered for chat."

## Phase 4 restated

- **Goal:** parked failures become verified examples through a hosted teacher, inside a nightly spend cap, with
  provenance, and with no personal data leaving the PC.
- **Done when (spec, verbatim):** "Swapping the teacher profile needs no code change. No teacher request contains memory
  text."
- **Long run:** none of its own. The real teacher run joins the final end-to-end test once Jordan supplies the key and
  the cap.

## Global Constraints

- Engine modules stdlib only; no new NuGet package. Every number is a setting.
- **Task text only.** A teacher request is built from the parked task's problem text and its check type ("answer with a
  number", "write a Python function that passes hidden tests"), never its hidden tests.
  - **Never sent:** memory, conversation logs, knowledge-base claims, the student's replies, file paths, or the user's
    name.
  - **Enforced twice:** (1) the builder takes only `(text, check_kind)`; (2) a guard refuses any request whose body
    contains any memory item's text, or text from the chat conversations folder or the work log's replies. Tests pin
    both.
- **The teacher grades nothing alone.** Its answer counts only if the task's own rank-1 or rank-3 check passes it.
- **Hard stops until Jordan answers:**
  - the DeepSeek key;
  - the per-night spend cap;
  - opting out of DeepSeek training on inputs;
  - the open question "May always-on mode call the hosted teacher each night without asking, inside the cap?".
- Until those answers arrive, `teacher_enabled` is false, `teacher_night_budget_usd` is 0 and the teacher pass is
  skipped. Code and tests use fakes. No request is sent and nothing is downloaded.
- Launcher change: commit, push, then **hand the publish to the orchestrating session** (Jordan's instruction of
  2026-11-29).
- Gates: `python -m unittest`, `--self-test` and `--ui-smoke`, all green.

## For Jordan (escalated, not guessed)

1. **The DeepSeek key.** It is entered in the app's existing API-key store, under the env var name the profile names
   (`DEEPSEEK_API_KEY`).
2. **The teacher spend cap per night, in USD** (spec open question).
3. **Teacher calls each night without asking, inside the cap?** The spec proposes yes. Until he answers, the pass runs
   only when `teacher_enabled` is true.
4. **The DeepSeek account's opt-out** from training on inputs (spec: "opt out, confirm in the account"). Only he can do
   this. The profile records `opt_out_confirmed` as a date he gives.
5. **Model id and price.**
   - The spec gives API id `deepseek-flash`. The profile carries the model id and the per-million-token prices from the
     pricing page, read and dated when he supplies the key.
   - Spend is computed from the reply's `usage`, times the profile's prices.

## Decisions (mine, for your review)

1. **The teacher profile** is `<learning>/profiles/teacher-<slug>.json` and holds:
   - `name`, `endpoint` (base URL), `model`, `api_key_env`;
   - `terms_url`, `terms_checked` (date), `data_policy`, `opt_out_confirmed`;
   - `price_in_per_mtok` and `price_out_per_mtok`, `max_tokens`.

   The setting `teacher_profile` names the file. Swapping teachers means a new file plus that one setting. A custom
   worker of kind `teacher` in config.json is also accepted (spec: "Add teacher and senior kinds"). It is never offered
   for chat, and the profile can point at it by `worker_id` instead of `endpoint`/`model`.
2. **One verified answer: example or exam question, never both.** The spec says "A verified answer becomes an example
   and an exam question". Read literally, that would train on an exam item, which the exam rule forbids.
   - So each verified task goes to **exactly one** pile: with probability `exam_fraction` (0.3) its task becomes a new
     hidden-exam question (the student never sees it), otherwise the teacher's worked solution becomes an example.
   - The split is seeded per fingerprint, so a task always lands in the same pile.
   - Flagged for review.
3. **Verifying:** the same `learning.grade` as the student, on the teacher's reply. Answer tasks use their known answer.
   Code tasks run their hidden tests in the sandbox, which the teacher never sees.
   - If the check fails, nothing is kept. The fingerprint records one teacher attempt (cap `teacher_attempts` 1) and stays
     parked for the user's report.
4. **Budget:**
   - Before each request, the worst-case cost (prompt estimate plus `max_tokens` output at the profile's prices) must fit
     in what is left of the night's `teacher_night_budget_usd`; otherwise the pass stops and reports "budget".
   - Actual spend comes from `usage` and is appended to `<learning>/teacher_spend.jsonl` (time, night, fingerprint,
     tokens, USD, profile, model). Spend so far is recomputed from that file, so a crash never forgets spend.
   - Also capped by `teacher_max_items` (50) per night.
5. **Provenance:**
   - examples.db gains `source` ("student" | "teacher"), `teacher_profile`, `teacher_model` and `teacher_time`, migrated
     with ALTER TABLE.
   - The night report adds a `teacher` section: sent, verified, to examples, to exam, failed, skipped for budget, spend.
   - The manifest's dataset stats count teacher examples separately.
6. **The worked solution is trimmed to fit the student.** Answer tasks keep the teacher's steps, ending with "The answer is
   X." Code tasks keep the passing code block only. Replies longer than `max_reply_tokens` (1024) are not kept as
   examples, because the student could not reproduce them inside its limit.
7. **Known issue, recorded not fixed (orchestrating session's instruction):** trained candidates often run into the
   1,024-token reply limit (looping), as Phase 0 and the Phase 3 smoke run both found.
   - Decision 6 adds no looping examples from the teacher.
   - Phase 4's design does not otherwise cover it. A real fix (a repetition penalty at exam time, or training on shorter
     solutions) is left for after the real-size run measures it.

## Review Focus

1. **A memory item's text also appears in a parked task** (for example, the user typed it into the backlog). The guard
   refuses that task, skips it and reports "privacy". It is never sent. Test: `test_memory_overlap_is_refused_not_sent`.
2. **The teacher endpoint errors, times out or returns no `usage`.** The pass stops for that night. With no `usage`, spend
   is charged at the worst case, never 0. Test: `test_missing_usage_charges_worst_case`.
3. **The budget is reached mid-pass.** No request starts that could exceed the cap. Test:
   `test_budget_never_exceeded_worst_case`.
4. **The teacher's code reply passes only by printing the marker.** The existing assert-marker check applies, because it
   uses the same `learning.grade`. Test: `test_teacher_code_reply_graded_like_student`.
5. **The key is missing, or the teacher is disabled.** The pass is skipped with a clear reason, and the night continues.
   Test: `test_no_key_skips_pass`.

---

### Task 1: teacher profile, worker kind, settings

**Files:** `learning.py`, `orchestrator.py`, `test_orchestrator.py`, new `teacher.py` and `test_teacher.py`.
- `learning.DEFAULTS` gains: `teacher_enabled` false, `teacher_profile` "profiles/teacher-deepseek-v4-1-flash.json",
  `teacher_night_budget_usd` 0, `teacher_max_items` 50, `teacher_attempts` 1, `teacher_timeout_seconds` 300.
- `orchestrator.custom_workers` accepts kind `teacher` (and `senior`, for phase 6), validated like the others, and
  `specialist_titles`/chat never list them.
- `teacher.load_profile(folder, settings) -> dict` writes a default DeepSeek profile when it is missing: model
  "deepseek-flash", `api_key_env` "DEEPSEEK_API_KEY", `terms_url` from the spec, `terms_checked`, `opt_out_confirmed`
  and prices left null. A profile with null prices refuses to run, with reason "prices not set".
- Tests:
  - `test_teacher_kind_never_offered_for_chat`
  - `test_profile_defaults_written_once`
  - `test_null_prices_refuse`

### Task 2: the request builder, privacy guard, budget

**Files:** `teacher.py`, `test_teacher.py`.
- `build_request(task, profile) -> dict` uses `task.payload.text` plus a check-kind instruction only.
- `guard(body: str, folder) -> str | None` returns the reason it refuses. It loads memory items through `memory.Memory`,
  and conversation and work-log reply text from the work log (replies only).
- `Budget(folder, night, settings, profile)` has `can_send(est_in, max_out) -> bool` and `charge(usage|None)`, and reads
  and appends `teacher_spend.jsonl`.
- Tests:
  - `test_request_has_task_text_only` (a fixture with memory, conversation and log text: none of it is in any body)
  - `test_memory_overlap_is_refused_not_sent`
  - `test_budget_never_exceeded_worst_case`
  - `test_missing_usage_charges_worst_case`
  - `test_spend_survives_restart`

### Task 3: the teacher pass and provenance

**Files:** `teacher.py`, `sleep.py`, `test_sleep.py`, `test_teacher.py`.
- `teacher_pass(folder, night, ask_teacher, run_check, settings, profile) -> dict`:
  - Reads `parked.jsonl` (not yet tried by the teacher).
  - Per task: guard, then budget, then ask, then `learning.grade`.
  - Verified tasks are split per Decision 2 into the example set (provenance) or `exam/<family>/hidden.jsonl`. The
    student never sees these; they are appended with a `source: "teacher"` mark.
- `sleep.run_night` step 4 calls it when enabled, the key is present and the budget is above 0. Otherwise the report says
  why it was skipped.
- Tests:
  - `test_verified_answers_become_examples_or_exam_never_both`
  - `test_failed_verification_keeps_nothing`
  - `test_teacher_code_reply_graded_like_student`
  - `test_no_key_skips_pass`
  - `test_night_report_teacher_section`
  - `test_dataset_counts_teacher_examples`

### Task 4: Done-when tests and the swap

- `test_swapping_teacher_profile_needs_no_code_change`: two profile files on two fake endpoints. Changing
  `teacher_profile` sends to the other endpoint and model, and provenance records the new profile.
- `test_no_teacher_request_contains_memory_text`: end to end through `run_night` with a fake HTTP teacher that captures
  every body, with memory seeded with distinctive strings. None appear.

### Task 5: Learning page, Teacher section

**Files:** `MainWindow.LearningPage.cs` and its self-test.
- The section shows the profile file (a picker over `profiles/teacher-*.json`), enabled on or off, the night budget in USD
  (saved to settings.json; refuses negative or non-numeric input), whether the key env var is set (yes or no, never the
  value), the opt-out date, and tonight's and last night's spend from `teacher_spend.jsonl`.
- A muted line reads: "Only task text is sent. Memory and conversations never leave this PC."
- Self-test covers the budget validation and the spend summary parsing. `--ui-smoke` covers the section rendering.
- Commit and push. The orchestrating session publishes.

### Task 6: gates and checkpoint

- Run `python -m unittest`, `--self-test` and `--ui-smoke`. Get a fresh review (spec plus diff). Do the fix round.
- **Checkpoint to the orchestrating session before any real teacher call:** the list of Jordan's five answers, plus a
  ready one-command smoke check, `--learn-teacher-check <folder>`. It sends one parked GSM8K task with a $0.01 cap and
  prints the request body, the verdict and the spend.
