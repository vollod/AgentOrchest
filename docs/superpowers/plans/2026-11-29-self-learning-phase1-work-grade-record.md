# Self-learning phase 1: work, grade, record — implementation plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** the student (Gemma 4 E2B, base GGUF, no adapter yet) works through checkable tasks unattended: it takes them from
the backlog and from downloaded problem sets, has each one graded by a known answer or by running tests in the command
sandbox, and records everything in the work log and the task ledger. No training.

**Architecture:** a new stdlib-only module `learning.py` beside `orchestrator.py` (as `sandbox.py` is) holds the stores, the
importer, the picker, the graders, the day loop and the audit; it takes the model call and the sandbox runner as plain
callables, so its tests need no GPU, network or sandbox. `orchestrator.py` gains `--learn <folder>`, which builds those two
callables from what the engine already has (`ask_once` over a `llama_ensure`-served student role, and `command_runner`) and
runs the loop. Everything lives in the learning folder (`%APPDATA%\Agent Orchestrator\learning` in real use).

**Tech Stack:** Python standard library only (`sqlite3`, `json`, `urllib`, `hashlib`, `random`, `re`); the app's
llama-server b12686; the existing AppContainer sandbox (`sandbox.py`, set up on this PC: setup done, environment protected).

**Spec:** `docs/Self-Learning Small Model Design Spec (Gemma 4 E2B first).md`: "Phases" row 1; "Stores and the day and night
loop" (work log, task ledger); "Tasks: where they come from and how repeats are avoided"; "Graders and the exam" (ranks 1 and
3, and "The first exam for each family is a held-out slice ... split into the two halves before the student sees any of
it"); "Models and roles" (student profile); "Always-on rules" (sandbox only, no new permissions, protected files, stop).
Phase 0 results: `spikes/phase0-lora/README.md`.

## Phase 1 restated

- **Goal:** the day lane without the night lane: pick new checkable tasks, do them, grade them with outside checks, and log
  everything, unattended.
- **Done when (spec, verbatim):** "A 24-hour unattended run repeats no fingerprint except scheduled rechecks, and every
  logged task has a verdict and a grader."

## Global Constraints

- `orchestrator.py` and `learning.py` import only the standard library. No new dependency anywhere.
- Every number the spec marks proposed, and every size this plan picks, is a key in `<learning>\settings.json` with the
  default below; the file is written with defaults on first run and the user's values win. No constants.
- Every task arrives with its check or is rejected at intake (spec: "every task must arrive with its check or it is rejected").
- Exam items are split off at import, before the student sees any item of the family, and are never queued as tasks.
  The exam folder is never granted to the sandbox, and the student gets no file tools in phase 1.
- Unattended means no questions: the loop never calls `ask_user`; commands run with network off and no extra write folders;
  a command that would need either fails the task's check instead.
- Nothing is sent to a hosted model; the student is local. No memory or conversation data is read.
- Data files under `%APPDATA%` are created only by processes started through WMI (`Invoke-CimMethod Win32_Process -MethodName
  Create`), never from this session's shell (project memory: Claude's AppData is virtualised). Tests use temp folders.
- No launcher change in phase 1 (the Learning page belongs to later phases), so no publish.
- Commit and push each verified task to master (standing instruction). Never commit App.xaml.cs, requests.txt, voices/ or
  the spec.
- Before reporting done: `python -m unittest` and the launcher's `--self-test`, both green.

**Stop and ask if:** Python cannot run inside the AppContainer sandbox (Task 4's check), the student GGUF will not serve
through `llama_ensure`, or the 24-hour run cannot be kept free of other GPU use (see Decision 7).

## Downloads (need Jordan's approval)

| Name | Source (fetched by the importer, stdlib `urllib`) | Size | Licence |
| --- | --- | --- | --- |
| GSM8K | `https://raw.githubusercontent.com/openai/grade-school-math/master/grade_school_math/data/train.jsonl` and `.../test.jsonl` | ~5 MB | MIT |
| BIG-Bench Hard (27 tasks) | `https://raw.githubusercontent.com/suzgunmirac/BIG-Bench-Hard/main/bbh/<task>.json` | ~3 MB | MIT |
| MBPP (full, 974 problems) | `https://raw.githubusercontent.com/google-research/google-research/master/mbpp/mbpp.jsonl` | ~0.6 MB | CC BY 4.0 |

The importer records each file's URL, licence, SHA-256 and fetch date in `problem-sets/manifest.json`. No model download:
the student GGUF is Phase 0's `W:\.llm_models\spike-phase0\gguf\base-Q8_0.gguf`, copied (4.7 GB, local) to
`W:\.llm_models\gemma-4-E2B-it-Q8_0.gguf` so the student profile does not point into the spike folder.

## Decisions (mine, for your review)

1. **Families:** the spec's proposed first families. `gsm8k` (arithmetic, known answers, rank 3), `bbh` (logic, known
   answers, rank 3), `mbpp` (small coding tasks with tests, reality, rank 1). Feed predictions wait for phase 2's feeds.
2. **Exam split at import:** a family's official test split becomes its exam where one exists (GSM8K test 1,319; MBPP test,
   task ids 11–510, 500); BBH has none, so `exam_fraction` (0.3) of each of its 27 tasks is held out. Each exam is split
   into `visible.jsonl` and `hidden.jsonl` halves with `exam_seed` (0). Phase 0 found 5.6% answer disagreement between
   numerically equal builds, so the exams are kept large; phase 3 measures their noise.
3. **Fingerprint:** `sha256(kind | subject | input_version)`: kind = family (or `backlog:<kind>`), subject = the item's
   source id, input version = SHA-256 of the item's normalised text plus its check. Exact duplicates after normalisation
   (lowercase, collapsed whitespace) are dropped at import.
4. **Compare meaning (rule 3):** a backlog item whose word-set Jaccard similarity to any queued or finished task of the same
   kind is at least `meaning_threshold` (0.9) is skipped as a reworded copy. Problem-set items are not compared with each
   other (their ids are distinct and an all-pairs check over ~15k items is too slow); they rely on the exact-duplicate rule.
5. **The only repeats the ledger schedules:** a passed task gets rechecks after `recheck_days` ([1, 7, 30]); a failed task is
   retried after `retry_delay_hours` (24) up to `retry_cap` (3) attempts in all, then parked for the teacher. The audit
   accepts a repeat only if the ledger scheduled it and it ran at or after its due time. **This needs your ruling:** the
   spec says a mastered task is rechecked (mastery is phase 5's frontier rule), and its retry rule repeats a fingerprint
   that the "Done when" otherwise forbids. Phase 1 as written treats both as scheduled repeats.
   **Ruling (2026-11-29): approved as a provisional rule — provisional until Phase 5.** Two problems stay open for Phase 5:
   (a) how many rechecks to run (rechecking every passed task at 1, 7 and 30 days is broader than the spec's "a mastered
   task" and at scale would turn most work into rechecks); (b) skipping a repeat when the student build and the prompt
   are unchanged since the last attempt (at temperature 0 it gives the same reply, which is busywork, an anti-goal).
   Neither bites inside the 24-hour run (nothing falls due). To give Phase 5 the data, every work-log row records the
   student build id: `{"gguf": <file name>, "gguf_sha256_head": <SHA-256 of the file's first 16 MB>, "adapter": <file
   name or null>}`.
6. **Student turn:** one completion per task, thinking off, temperature 0 (`student_sampling` setting), no tools. Known-answer
   prompts end "Finish with: The answer is <answer>."; MBPP prompts give the description and its three test asserts (the
   standard MBPP prompt) and ask for one Python code block. The loop grades the reply; the student never runs anything.
7. **GPU sharing:** the student loads through `llama_ensure` like any role, so (multi-model `never`) it unloads whatever else
   is on the GPU. "Chat comes first" is phase 5. The 24-hour run therefore needs AO's chat and project runs left unused
   for the day; the loop reloads the student if something else unloads it, and an interrupted task is retried, not logged.
8. **Stopping:** the loop stops at a task boundary when `<learning>\STOP` exists, when `hours` (default 24) have passed, or
   on Ctrl+C. Nothing else in phase 1; the one-control Stop is phase 5's.

## Review Focus

1. **A crash or kill mid-task** (power, the user closes things) → the ledger is updated only after the work-log line is
   written, so a restart re-runs that task once and the audit sees one logged attempt, not two.
2. **A reply with no extractable answer or no code block** → logged as a `fail` with the grader that tried, never skipped.
3. **Student code that hangs, prints forever, or tries the network or files outside its folder** → the sandbox timeout
   (`code_timeout_seconds`, 10) and the AppContainer end it; the verdict is `fail` with the output tail recorded.
4. **A malformed backlog line, or one without a check** → rejected with a reason in `backlog-rejected.jsonl`; the loop
   carries on.
5. **Re-running the importer** (or a changed upstream file) → existing fingerprints are untouched, exam items never move
   into the task pool, and changed items get a new input version (a new task), not an edit of the old one.

---

### Task 1: settings, ledger and work log

**Files:**
- Create: `learning.py`
- Create: `test_learning.py`

**Interfaces:**
- Produces:
  - `DEFAULTS: dict` with `hours 24`, `retry_cap 3`, `retry_delay_hours 24`, `recheck_days [1, 7, 30]`,
    `meaning_threshold 0.9`, `exam_fraction 0.3`, `exam_seed 0`, `code_timeout_seconds 10`, `max_reply_tokens 1024`,
    `student_profile "profiles/student-gemma-4-e2b.json"`, `student_sampling {"temperature": 0}`.
  - `load_settings(folder: Path) -> dict` — writes `settings.json` with DEFAULTS if missing; returns DEFAULTS overlaid with
    the file's keys.
  - `class Ledger(path: Path)` over SQLite table `tasks(fingerprint PK, kind, family, subject, input_version, source,
    payload JSON, check_json JSON, state, attempts, passes, last_verdict, next_due REAL NULL, due_reason, created REAL,
    updated REAL)` with states `queued | passed | failed | parked`. Methods: `add(task: dict) -> bool` (False when the
    fingerprint exists), `get(fp) -> dict | None`, `record(fp, verdict: str, now: float, settings: dict) -> None`
    (applies Decision 5: pass → `passed`, next recheck due; fail → `failed` with retry due, or `parked` at the cap),
    `due(now) -> list[dict]` (scheduled repeats whose `next_due <= now`), `queued() -> Iterator[dict]`, `all() -> list`.
  - `class WorkLog(folder: Path)` — `append(row: dict) -> None` to `log/YYYY-MM-DD.jsonl` (UTC day), flushed and fsynced per
    line; `rows() -> Iterator[dict]` across all days in order.

- [ ] **Step 1: Tests first** in `test_learning.py`: `test_settings_defaults_written_and_user_values_win`;
  `test_ledger_add_refuses_known_fingerprint`; `test_pass_schedules_rechecks_1_7_30_days` (record pass at t → `next_due`
  t+1d, after the recheck at t+1d → t+7d, then t+30d, then none); `test_fail_retries_then_parks_at_cap` (3 fails → state
  `parked`, `next_due` None); `test_worklog_rows_span_days_in_order`. Run `python -m unittest test_learning` → fails (no module).
- [ ] **Step 2: Implement** per Interfaces; `record` reads `retry_cap`, `retry_delay_hours`, `recheck_days` from settings.
- [ ] **Step 3:** `python -m unittest test_learning` → OK.
- [ ] **Step 4: Commit and push** "Learning: settings, task ledger and work log (phase 1)".

### Task 2: problem-set importer and exam split

**Files:**
- Modify: `learning.py`, `test_learning.py`

**Interfaces:**
- Consumes: `Ledger`, `load_settings`.
- Produces:
  - `SOURCES: list[dict]` — the three rows of the Downloads table (family, urls, licence, parser name).
  - `import_sets(folder: Path, fetch: Callable[[str], bytes] = urlopen_bytes, now: float | None = None) -> dict` — fetches,
    writes raw files and `problem-sets/manifest.json`, splits exams into `exam/<family>/visible.jsonl` and `hidden.jsonl`
    (Decision 2) only for families that have no exam yet, and `Ledger.add`s every non-exam item. Returns
    `{family: {"tasks": n, "exam_visible": n, "exam_hidden": n, "duplicates": n}}`.
  - Task dict shape (used by every later task): `{"fingerprint", "kind", "family", "subject", "input_version", "source",
    "payload": {"prompt": str}, "check": {"type": "answer", "answer": str} | {"type": "tests", "code": str, "setup": str}}`.
  - `fingerprint(kind: str, subject: str, text: str, check: dict) -> tuple[str, str]` → (fingerprint, input_version).

- [ ] **Step 1: Tests first**, with a fake `fetch` serving tiny in-memory copies of each format:
  `test_import_splits_exam_before_queueing` (no exam item's text appears in any ledger task);
  `test_exam_halves_are_disjoint_and_stable` (same seed → same split on a second import);
  `test_reimport_adds_nothing_and_keeps_exam` (second run: 0 new tasks, exam files unchanged);
  `test_changed_item_is_new_task` (edited text → new fingerprint, old row untouched);
  `test_manifest_records_licence_and_sha256`. Run → fail.
- [ ] **Step 2: Implement.** Parsers: GSM8K `#### N` → answer (commas removed); BBH `{"examples": [{"input","target"}]}`,
  subject `<task>/<index>`; MBPP `{"task_id","text","code","test_list","test_setup_code"}`, check type `tests` with the
  asserts joined, prompt = text + the three asserts.
- [ ] **Step 3:** `python -m unittest test_learning` → OK.
- [ ] **Step 4: Commit and push** "Learning: problem-set importer with the exam split before any task is queued".

### Task 3: backlog intake, picker and graders

**Files:**
- Modify: `learning.py`, `test_learning.py`

**Interfaces:**
- Consumes: `Ledger`, the task dict shape, `fingerprint`.
- Produces:
  - `intake_backlog(folder: Path, ledger: Ledger, settings: dict) -> int` — reads `backlog.jsonl` lines
    `{"id", "kind", "prompt", "check": {...}}`, rejects malformed or check-less lines to `backlog-rejected.jsonl` with a
    reason, skips reworded copies (Decision 4), adds the rest with source `backlog`; moves consumed lines out of
    `backlog.jsonl` into `backlog-taken.jsonl`. Returns the number added.
  - `pick(ledger: Ledger, now: float) -> dict | None` — order: due scheduled repeats (oldest due first), then queued backlog
    tasks, then queued problem-set tasks rotating across families; None when nothing is due or queued (idle).
  - `extract_answer(text: str) -> str | None` and `normalise(answer: str) -> str` — Phase 0's `score.py` rules (comma, `$`,
    trailing zeros, last "The answer is", else last number) extended for BBH: an option letter `(A)`, `True/False`,
    `valid/invalid`, `Yes/No` and free words compare case-insensitively after stripping punctuation at the ends.
  - `extract_code(text: str) -> str | None` — the last fenced code block (```python or plain ```).
  - `grade(task: dict, reply: str, run_check: Callable[[str, float], tuple[int | None, str]], settings: dict) -> dict` →
    `{"verdict": "pass" | "fail", "grader": {"rank": 1 | 3, "name": "tests" | "known_answer"}, "detail": str}`. For tests:
    writes nothing itself; calls `run_check(program_text, timeout)` where program = setup + code + asserts; exit 0 is a pass.

- [ ] **Step 1: Tests first:** `test_backlog_rejects_line_without_check`; `test_backlog_skips_reworded_copy` (0.9 Jaccard);
  `test_pick_prefers_due_repeat_then_backlog_then_rotates_families`; `test_pick_returns_none_when_idle`;
  `test_extract_answer_cases` (Phase 0's six cases plus `"(B)"`, `"The answer is False."`, `"the answer is valid"`);
  `test_grade_known_answer_no_answer_is_fail`; `test_grade_tests_uses_runner_exit_code` (fake runner: 0 → pass, 1 → fail,
  None (timeout) → fail with "timed out"); `test_grade_tests_no_code_block_is_fail`. Run → fail.
- [ ] **Step 2: Implement** per Interfaces.
- [ ] **Step 3:** `python -m unittest test_learning` → OK.
- [ ] **Step 4: Commit and push** "Learning: backlog intake, task picker, known-answer and test graders".

### Task 4: the day loop and `--learn`

**Files:**
- Modify: `learning.py`, `test_learning.py`, `orchestrator.py` (argument, dispatch in `_run`, and one builder function)
- Create (by WMI, not committed): `%APPDATA%\Agent Orchestrator\learning\profiles\student-gemma-4-e2b.json`

**Interfaces:**
- Consumes: everything above; from `orchestrator.py`: `role_settings`/`ask_once`, `llama_ensure`, `command_runner`, `emit`.
- Produces:
  - `run_day(folder: Path, ask: Callable[[dict], str], run_check, settings: dict, clock=time.time,
    should_stop: Callable[[], bool] = ...) -> dict` — loop: stop checks (STOP file, `hours`, `should_stop`); `intake_backlog`;
    `pick`; when idle, sleep `idle_poll_seconds` (60, a setting) and continue; else `ask(task)` → `grade` → `WorkLog.append(
    {"time", "fingerprint", "family", "kind", "attempt", "scheduled": due_reason | None, "build": <student build id,
    Decision 5>, "goal": prompt, "reply", "verdict", "grader", "detail", "seconds"})` (`run_day` takes `build: dict`) → `Ledger.record`. An exception from `ask` (model unloaded, server died) is logged to
    `incidents.jsonl` and the task is left unrecorded so it is picked again. Emits `learn_task` events. Returns counts.
  - Student profile JSON: `{"name": "Gemma 4 E2B", "weights_id": "unsloth/gemma-4-E2B-it", "gguf":
    "W:\\.llm_models\\gemma-4-E2B-it-Q8_0.gguf", "adapter": null, "chat_template": "gemma-4", "context": 8192,
    "recipe": <Phase 0's recipe>, "train_memory_gb": 12, "trains_on": "this PC"}`, written by `--learn` with these
    values when the profile file is missing (so a scratch folder works), and never overwritten.
  - `orchestrator.py`: `--learn FOLDER` (with `--import-sets` to run the importer first). It turns the profile into
    `config["roles"]["student"] = {"auto_load": {"model_path": gguf, "gguf_file": gguf, "max_seq_length": context,
    "gpu_layers": -1, "gpu_memory_mode": "manual", "n_parallel": 1, "llama_extra_args": ["--flash-attn", "on"]},
    "sampling": settings["student_sampling"], "timeout_seconds": 600}`; `ask = lambda task: ask_once(config, "student",
    LEARN_SYSTEM, task["payload"]["prompt"], interactive=False, thinking=False)`; `run_check` writes the program to a fresh
    `<sandbox home>\learn\<fingerprint>\task.py` and runs `python task.py` through `command_runner([that folder], {"session":
    "learn", "permissions": "safe", "sandbox": {"network": False, "home": <sandbox home>}})`.

- [ ] **Step 1: Tests first** (fake `ask`, fake `run_check`, fake clock): `test_run_day_logs_every_task_with_verdict_and_grader`;
  `test_run_day_stops_on_stop_file_and_hours`; `test_ask_error_goes_to_incidents_and_task_is_repeated_once`;
  `test_crash_between_log_and_record_reruns_once` (Review Focus 1: simulate by appending the log row then raising before
  `record`; the next run logs it again with the same attempt number, and the audit counts it once — see Task 5);
  `test_idle_sleeps_without_logging`. Run → fail.
- [ ] **Step 2: Implement** `run_day`, then the `--learn` wiring in `orchestrator.py`.
- [ ] **Step 3:** `python -m unittest test_learning` → OK, then `python -m unittest test_orchestrator` → OK (untouched paths).
- [ ] **Step 4: Sandbox check (stop-and-ask gate).** From a scratch learning folder on Y: (not AppData), run
  `python orchestrator.py --learn <scratch> --import-sets` with `hours` 0.05 and the env vars the launcher sets
  (`AGENT_ORCHESTRATOR_LLAMA_SERVER`, `AGENT_ORCHESTRATOR_GGUF_DIRS`). Expected: at least one task of each family logged,
  at least one MBPP task graded `pass` by the sandbox (proving Python runs in the AppContainer), the student unloaded at the
  end. If no MBPP task can pass because Python will not start in the sandbox: stop and ask.
- [ ] **Step 5: Commit and push** "Learning: the day loop and --learn (student works, graders grade, all logged)".

### Task 5: the audit and the 24-hour run

**Files:**
- Modify: `learning.py`, `test_learning.py`

**Interfaces:**
- Produces: `audit(folder: Path) -> dict` and `python learning.py audit <folder>` printing `AUDIT OK` or the failures:
  every work-log row has `verdict in {pass, fail}` and a `grader` with rank and name; every fingerprint logged more than
  once has each later row marked `scheduled` with a reason the ledger gives and a time at or after that due time (a row
  repeated by a crash, same fingerprint and attempt, counts once); and the span from first to last row. Returns
  `{"rows", "tasks", "repeats_scheduled", "repeats_unscheduled", "missing_verdict", "hours_covered", "by_family"}`.

- [ ] **Step 1: Tests first:** `test_audit_passes_clean_log`; `test_audit_flags_unscheduled_repeat`;
  `test_audit_flags_missing_grader`; `test_audit_counts_crash_duplicate_once`. Run → fail; implement; run → OK.
- [ ] **Step 2: Commit and push** "Learning: the phase 1 audit".
- [ ] **Step 3: Prepare** (through a WMI-created process): copy the GGUF (Downloads note), create the real learning folder's
  student profile, run `--import-sets`. Check that AO's chat and project runs are idle (Decision 7).
- [ ] **Step 4: Start the 24-hour run** through WMI: `python orchestrator.py --learn "%APPDATA%\Agent Orchestrator\learning"`
  with the launcher's env vars, output to `Y:\Programs\Agent Setup\.scratch\learn-run.log`. Report the start time to the
  orchestrating session.
- [ ] **Step 5: After it ends,** run the audit (through WMI, result written to Y:) — expected `AUDIT OK`, `hours_covered`
  ≥ 24, `repeats_unscheduled 0`, `missing_verdict 0`.
- [ ] **Step 6: Gates:** `python -m unittest` and `dotnet build` + `--self-test`, both green. Report: tasks by family,
  pass rates, scheduled repeats, incidents, the audit output.
