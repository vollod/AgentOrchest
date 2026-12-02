# Text to Speech tab in WPF: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Replace the WebView2 Text to Speech page with a code-built WPF page that has every feature and rule the web page has, so no WebView2 is created for this tab.

**Architecture:** The bridge's command handlers (`RegisterStudio`, `RegisterTtsSettings`, `RegisterTtsVoices`, the Chatterbox registrations) are the tab's tested logic: guards, confirms, clamping, refusals. Keep them. `TtsBridge` stays as an in-process command table with no WebView; the WPF page calls it through a typed helper, and its pushed events re-render the visible WPF panel. Only the WebView transport and the HTML/CSS/JS page are deleted. The UI is code-built like `MainWindow.LearningPages.cs`, in `TtsView`, and copies the layout and look of `docs/concepts/tts-tab-concept.html`. The old WPF builders from `487209e^` serve as templates.

**Tech Stack:** C# / WPF (.NET 8), NAudio. No new packages.

**Spec:** `docs/superpowers/specs/2026-11-30-tts-wpf-rebuild-design.md`

**Groundwork (read the sections your task names; do not re-research):** `.scratch/tts-wpf-groundwork-A.md` (old WPF code mapped to today's methods, every bridge method, push events, host references, every smoke check) and `.scratch/tts-wpf-groundwork-B.md` (Studio controls and states, the WPF page pattern, brush keys and styles, the concept's sizes). These live in the main checkout `Y:\Programs\Agent Setup\.scratch\`, not in the worktree.

## Global Constraints

- Every feature, setting, label, limit, guard, confirm and error text the web tab has today carries over (the concept sets the look; the app sets the content). Never drop one.
- No WebView2 is created when the Text to Speech tab opens or is used.
- Keep `OpenTts(string tab = "studio")`, `CloseTts()`, `_ttsTab` and the `TtsView` grid, so the callers in ImageGen, LearningPages, ModelHub, RemoteApi, Screenshots, SkillsPage, WorkerTabs, Dictation and the Sidebar stay unchanged. `CloseTts()` still stops Studio playback (`StudioHalt(false)`).
- Page title `Text to Speech` with a `TTS` tag. Sub-tabs `Studio`, `Voices`, `Reading & playback`, `Dictation`, opening on Studio. The sub text is the same as the web page's.
- Themed only through existing DynamicResources (`AppBackground`, `Card`, `Hover`, `Border`, `TextPrimary`, `Muted`, `Accent`, `AccentLight`, `OnAccent`, `DisplayFont`, `MonoFont`) and existing styles (`PrimaryButton`, `GhostButton`, `SectionHeader`, `SettingHint`, `SettingsDivider`, `SegToggle`, `ChipToggle`, `ToggleSwitch`). The error colour comes from the app's existing `LearningRed` logic, not a new hard-coded value. No new global styles.
- Page actions go through the command table with the same command names and args the web page sent (see `web/desktop/tts.js` until Task 5 deletes it). A delete or uninstall shows `Choose(...)`, using the old WPF confirm text in groundwork A, and passes `confirmed:true` only after the user confirms.
- Refresh on the same triggers the page was pushed on (groundwork A §B7). Coalesce on the Dispatcher; never rebuild a control the user is typing in or dragging.
- No new NuGet packages and no downloads. Settings file formats are unchanged.
- Gates: build `dotnet build launcher/AgentOrchestrator -c Debug --no-incremental -o .scratch/selftest-bin` (inside the worktree), then `.scratch/selftest-bin/"Agent Orchestrator.exe" --self-test` (exit 0) and `--tts-smoke` (exit 0). Never run `--ui-smoke` or the engine unittest suite. Keep `--ui-smoke` checks compiling and correct. Never weaken a check: a web-page check becomes the same check on the WPF controls.
- WPF controls the smoke drives get `AutomationProperties.Name`. Reuse the old names from groundwork A §D where one exists.
- Commit to branch `tts-wpf` with `git commit -F <file>`, ending the message with `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.

## Review Focus

1. Typing in the Studio text box or a Reading field while a push arrives (a download's progress, a phone voice change): the edit and the caret survive.
2. Dragging a slider (speed, a blend weight, the clip selection) while a refresh fires: the drag is not reset.
3. Leaving the tab mid-speak, mid-export or mid-recording: playback stops, an export carries on and lands, a recording stops cleanly. Nothing keeps running against a hidden page.
4. Switching theme (to Parchment and back) with the tab open: every card, field, chip and the error colour follow, with no hard-coded colour left behind.
5. Opening the tab 20 times in a row (sidebar, then Images, then back): the page is not duplicated, event subscriptions are not stacked, and no WebView2 process starts.

---

### Task 1: WPF page shell, in-process bridge, Reading & playback, Dictation

**Files:** rewrite `MainWindow.TtsPage.cs` (WPF shell). New `MainWindow.TtsReadingPage.cs` (Reading & playback and Dictation panels). Modify `TtsBridge.cs` (in-process call), `MainWindow.xaml.cs` (drop the `TtsForward` key branch at ~5434 so window shortcuts apply as on other pages; drop `PushTtsTheme()` at ~6343), `MainWindow.TtsSmoke.cs`.

**Interfaces (produced for Tasks 2-5):**
- `TtsBridge.Call(string cmd, JsonElement args) : Task<JsonElement>`, which runs the handler and returns its result serialized to JSON. A handler exception or an unknown cmd throws `TtsCommandException(message)`. `Receive` stays for the smokes.
- `MainWindow.Tts(string cmd, object? args = null) : Task<JsonElement>` serializes the args and calls the single page bridge. `TtsTry(...)` does the same, but shows the error message in the calling panel's status line (or as a toast when the panel has none) and returns null.
- One page bridge, created once on first `OpenTts`, with every Register* call. Its post callback routes `{event,data}` to `TtsOnEvent(string evt, JsonElement data)`, which updates the matching panel on the Dispatcher (coalesced).
- Helpers in `MainWindow.TtsPage.cs`: `TtsCard()`, `TtsCaption(text)`, `TtsField(...)` (8 px field look), `TtsChip(text)`, `TtsSeg(params string[])`, `TtsSlider(label, min, max, step, format)`. Later tasks reuse these.
- The page shell holds four panel containers keyed `studio`, `voices`, `reading`, `dictation`. `ShowTtsTab(string)` sets `_ttsTab` and runs the web page's on-switch behaviour (groundwork B §1h). Tasks 2-4 fill the `voices` and `studio` containers. Until then they show a "being rebuilt" note.

- [ ] Step 1: In `MainWindow.TtsSmoke.cs`, replace `TtsWebSmoke`'s page-level parts with WPF checks:
  - `OpenTts()` shows `TtsView` with no `WebView2CompositionControl` under it;
  - `+Images` hides it;
  - dictation with no model toasts and opens the `dictation` sub-tab;
  - Settings has no Voice tab;
  - 20 opens leave one page instance.

  Rewrite `TtsReadingPageSmoke` on the WPF controls with the same assertions (groundwork A §D). Run them and expect them to FAIL.
- [ ] Step 2: Add `TtsBridge.Call` and the shell. Build the Reading & playback panel: engine switch, Read replies aloud, voice, speed/volume/pause, test box and Play, speaker, Interrupt by talking, What gets read, Max chars, Voice per worker. Build the Dictation panel: speech model status, Download/Cancel/Delete with progress text, microphone. Both act through `reading.*` / `dictation.*`, laid out per the concept, using the old `BuildSpeakOut` and `FillMicrophones` (`git show 487209e^:launcher/AgentOrchestrator/MainWindow.SpeakOut.cs`) as templates.
- [ ] Step 3: Run the gates. Expect build OK, `--self-test` 0 and `--tts-smoke` 0. The bridge-level smokes (TtsStudioSmoke, TtsSettingsSmoke, TtsVoicesSmoke, TtsChatterboxSmoke) must stay green and unchanged. The web Studio and Voices page smokes may be disabled with a `// Task 4` / `// Task 2-3` marker until their tasks rewrite them; the marker is the only allowed temporary gap.
- [ ] Step 4: Commit.

### Task 2: Voices — Kokoro builds, custom voices (blends), library

**Files:** new `MainWindow.TtsVoicesPage.cs`; modify `MainWindow.TtsSmoke.cs`.
**Consumes:** Task 1's `Tts`/`TtsTry`, helpers and `voices` container.

- [ ] Step 1: Rewrite the Kokoro half of `TtsVoicesPageSmoke` on WPF controls with the same assertions:
  - build rows' status and Delete;
  - library Use disabled without a model;
  - a blend made and saved via the editor;
  - empty-name refusal;
  - the "brit" filter.

  Expect FAIL.
- [ ] Step 2: Build the Voices sub-tab with the Kokoro/Chatterbox view switch (view state only). For Kokoro, build:
  - build rows: choose, Download/Cancel with progress, Delete with `Choose`;
  - the blend editor: 2-4 rows, weights, name, Play, Save;
  - saved blends: play, Rename inline, Edit, Delete with `Choose`;
  - the library: search, grouped by accent, preview, Use.

  All of it goes through `kokoro.*` / `blend.*`. Templates: the old `BuildTtsModels`, `FillSavedVoices` and `FillLibrary`, plus the blend editor, from `487209e^`. Leave the Chatterbox view as a placeholder for Task 3.
- [ ] Step 3: Run the gates and expect them to pass. Commit.

### Task 3: Voices — Chatterbox install, voices, voice maker

**Files:** new `MainWindow.TtsChatterboxPage.cs`; modify `MainWindow.TtsSmoke.cs`.
**Consumes:** Task 1's helpers, and Task 2's Voices view switch.

- [ ] Step 1: Rewrite `TtsChatterboxPageSmoke` on WPF controls with the same assertions:
  - not-installed status and hint;
  - an 8 s file opens the editor with its waveform and status;
  - "AF_Heart" is refused;
  - a valid name saves into the list;
  - Delete confirms;
  - Record → Stop leaves a draft;
  - Uninstall confirms with its remove text.

  Expect FAIL.
- [ ] Step 2: Build the Chatterbox view:
  - install row: status, Install/Retry/Cancel with progress, Uninstall with `Choose`;
  - rights hint;
  - voice list: play, Rename, Edit, Delete except Default;
  - Add a voice: From a file…, Record/Stop with a level bar and the 20 s auto-stop, From this Kokoro voice;
  - the editor: waveform canvas with the selection, Start and Length sliders, play selection, Name, Temperature, Exaggeration and Cfg with their notes, stand-in picker, test sentence and Preview, Save/Cancel.

  All of it goes through `cb.*`, including `cb.level` / `cb.recorded` events. Template: the old `BuildChatterboxVoices` (`487209e^:.../MainWindow.ChatterboxVoices.cs`), re-pointed to today's clip draft.
- [ ] Step 3: Run the gates and expect them to pass. Commit.

### Task 4: Studio

**Files:** new `MainWindow.TtsStudioPage.cs`; modify `MainWindow.TtsSmoke.cs`.
**Consumes:** Task 1's helpers and the `studio` container. Spec of every control, state, call and error: groundwork B §1a-1g.

- [ ] Step 1: Rewrite `TtsStudioPageSmoke` on WPF controls with the same assertions:
  - Speak reads along and draws the waveform;
  - Export with the default name writes a file that is listed in Recent;
  - "a/b" shows the NameError text and writes nothing;
  - Export is disabled while speaking.

  Expect FAIL.
- [ ] Step 2: Build the Studio in two columns (`*` + 300). Left column:
  - composer with counts and estimate, Open text file, Clear, Speak (Ctrl+Enter);
  - status, note and error lines;
  - player: play/pause, waveform from `Peaks`, read-along sentence highlight, time;
  - export card: name with the `DefaultName` placeholder and live `NameError`; folder with Choose; quality 128/192/320; after saving; the where line; Export/Cancel; message.

  Right column: the Voice card (engine segment, voice, speed and the other sliders, save voice settings) and Recent exports (play, name, duration, open folder).

  All of it goes through `studio.*`, following the state machine in groundwork B §1b. Leaving the sub-tab pauses playback. Returning refreshes the voices, but not while making or exporting.
- [ ] Step 3: Run the gates and expect them to pass. Commit.

### Task 5: Remove the web page and its host

**Files:**
- Delete `web/desktop/tts.html`, `tts.css` and `tts.js`, after grepping that nothing else uses them.
- Remove from `MainWindow.TtsPage.cs` and `MainWindow.TtsSmoke.cs`:
  - `TtsOrigin`, the WebView fields, `TtsIdle` and the idle timer, `TtsRequests`, `TtsFailed`, `PushTtsTheme`, `TtsForward` / `TtsPageKeeps`;
  - the web-only smoke helpers (`Js`, `Until`) and checks (groundwork A §D, TtsWebSmoke's web items).
- Update `README.md` and any comments that call the tab a web page.

- [ ] Step 1: Grep `ao-tts.local`, `TtsIdle`, `_ttsWeb`, `TtsForward`, `desktop/tts` and `WebView2` in the TTS files; expect only the hits listed above. Delete them. Keep `WebServer.Asset` and the csproj `web\**` resource, because the phone app uses them.
- [ ] Step 2: Run the gates and expect them to pass. Also grep `WebView2CompositionControl` across the launcher: any remaining users are the in-app Browser or Terminal and stay. Commit.
