# Text to Speech Tab and Sidebar Regrouping Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Regroup the sidebar under three headers, merge Memory and Knowledge into one page, and add a Text to Speech tab
that takes over every Settings › Voice setting and adds a Studio for typing text, hearing it, and exporting MP3s.

**Architecture:** WPF launcher (`launcher/AgentOrchestrator`). Pure logic (names, paths, MP3, peaks) goes in a new static
`TtsStudio` class with a self-test. The Text to Speech tab is the app's first **web tab**: a pilot of a WPF frame that
hosts web pages for occasional tabs. `TtsView` holds a WebView2 that is created when the tab opens and disposed 60 s after
it closes. It loads embedded `web/desktop/tts.*` from a private origin and talks to C# through a JSON message bridge
(`TtsBridge`) that calls the existing voice logic. Every part of the tab is web: Studio, Voices, Reading & playback and
Dictation. The old WPF Settings Voice page is removed.

**Tech Stack:** .NET 8 WPF, Microsoft.Web.WebView2 1.0.2849.39 and NAudio 2.2.1 (both already referenced), plain HTML/CSS/JS (no build step, no framework).

**Spec:** `docs/superpowers/specs/2026-11-29-voice-tab-and-sidebar-design.md`. Concept: `docs/concepts/tts-tab-concept.html`.

## Global Constraints

- No new NuGet packages and no downloads. MP3 goes through `NAudio.MediaFoundation.MediaFoundationEncoder.EncodeToMp3`.
- Audio never leaves the PC: no hosted text-to-speech.
- Themed only through existing DynamicResources (`Card`, `Border`, `Muted`, `TextPrimary`, the accent brushes, `DisplayFont`); no hard-coded colours. The web tab gets those colours as CSS variables pushed from the same resources.
- The web tab loads nothing from the network: only embedded `web/` assets on its private origin.
- Sidebar copy exactly: `New`, `Search`, header `MODEL CONTROL`, `Model Hub`, `Model Settings`, `Remote API`, header `CREATOR SUITE`, `Images`, `Text to Speech`, header `INTELLIGENCE LAB`, `Skills`, `Learning`, `Memory & Knowledge`, then the CHAT and CODE sections.
- "Models Hub" becomes "Model Hub" everywhere the user sees it (sidebar, page title, toasts, tooltips).
- Page title `Text to Speech` with a `TTS` tag; sub-tabs `Studio`, `Voices`, `Reading & playback`, `Dictation`, opening on Studio.
- Default export folder: `Path.Combine(AppSettings.DataRoot, "TTS_Output")`, created on first export.
- Default file name: `yyyy-MM-dd_HH-mm_<slug>`, where the slug is the text's first 4 words joined by `-`, keeping only `[A-Za-z0-9_-]`, cut to 32 characters, or `speech` when that leaves nothing.
- Never overwrite: `name.mp3` exists → `name (2).mp3`, then `(3)`…
- Quality options 128 / 192 / 320 kbps, default 192.
- Settings › Voice is removed from the Settings window. Every "Settings > Voice" the user can read becomes "Text to Speech" (see Task 4's list).
- Moved settings keep their behaviour: every option and rule the Settings Voice page had exists in the web tab, with the same validation and saved fields. The voice logic (downloads, installs, synthesis, recording) is reused through the bridge, not rewritten.
- Tests: the gates are a build, `--self-test` and a new narrow `--tts-smoke` (Task 2 creates it, modelled on `--webapp-smoke`: same off-screen, behind-other-windows startup in `App.xaml.cs`, a 3-minute timeout, and only this plan's checks in `MainWindow.TtsSmoke.cs`). The user does not want the full `--ui-smoke` run unless they ask, so never run it. Still keep its checks correct: where this spec changes the behaviour a `--ui-smoke` check pins (the sidebar order, Settings › Voice → TTS tab, separate Memory/Knowledge pages → one page), update that check, and add the same check to `--tts-smoke` so it actually runs. Never weaken a check.
- Builds go to `-o "Y:\Programs\Agent Setup\.scratch\selftest-bin"` (`bin\Release` may be locked by the user's running app).
- Commit to the branch named in your handoff with `git commit -F <file>`, ending the message with the `Co-Authored-By` line.

## Review Focus

1. Long text with Chatterbox (a 3,000-word paste): Speak must not freeze the window. Generation runs off the UI thread, and Stop or editing cancels it. Pinned in Task 5's smoke (cancel mid-generation leaves the Studio usable).
2. Export before anything was generated, or after the text was edited since: Export generates first (or uses the audio heard only when the text is unchanged). It never saves stale audio. Pinned in Task 5.
3. A chosen export folder that no longer exists, or can't be written to: a clear toast, nothing saved, no crash. Pinned in Task 1 (`ExportError`) and Task 5.
4. File names Windows rejects: `CON`, a trailing dot or space, `a/b`. `NameError` flags them and Export refuses. Pinned in Task 1.
5. Chatterbox not installed, or failing at load: the Studio reads with the voice's Kokoro stand-in and shows the same note chat shows. Pinned in Task 5's smoke with the Chatterbox seam failing.
6. A failing bridge call, or no WebView2 runtime: the page shows the error text instead of hanging, and with no runtime the tab shows a WPF message. Pinned in Task 4 (unknown command → ok:false).

---

### Task 1: `TtsStudio` logic and its setting

**Files:**
- Create: `launcher/AgentOrchestrator/TtsStudio.cs`
- Modify: `launcher/AgentOrchestrator/Models.cs` (add `TtsStudioSettings` and `AppSettings.TtsStudio`)
- Modify: `launcher/AgentOrchestrator/App.xaml.cs` (register `TtsStudio.SelfTest()` in the self-test list)

**Interfaces:**
- Produces (all `internal static` in `TtsStudio`):
  - `string DefaultName(string text, DateTime now)`
  - `string? NameError(string name)`: null when it's fine; otherwise the message the UI shows. Empty or whitespace-only names return null, because empty means the default.
  - `string DefaultFolder` → `Path.Combine(AppSettings.DataRoot, "TTS_Output")`
  - `string UniquePath(string folder, string name)` → full path ending `.mp3` that does not exist yet
  - `string? ExportError(string folder)`: null when the folder exists or can be created and written; otherwise a message
  - `void EncodeMp3(float[] samples, int rate, int kbps, string path)`: mono float → 16-bit PCM → MP3 via `MediaFoundationEncoder.EncodeToMp3(reader, path, kbps * 1000)`
  - `float[] Peaks(float[] samples, int bars)`: max |sample| per bar, 0..1, length `bars` (all zeros for empty input)
  - `IReadOnlyList<string> Recent(string folder, int count)`: newest `*.mp3` by write time, at most `count`; empty when the folder is missing
- Produces in `Models.cs`: `internal sealed class TtsStudioSettings { string Folder = ""; int Kbps = 192; bool OpenAfter; }` (`Folder` "" = default) and `public TtsStudioSettings TtsStudio { get; set; } = new();` on `AppSettings`.

- [ ] **Step 1: Write `TtsStudio.SelfTest()` with these checks (local `Check(bool, string)` as in `ApiKeys.SelfTest`), all in a temp folder deleted at the end**

```csharp
var now = new DateTime(2026, 11, 29, 9, 5, 0);
Check(DefaultName("The storm rolled in just after midnight.", now) == "2026-11-29_09-05_The-storm-rolled-in", "default name");
Check(DefaultName("  ", now) == "2026-11-29_09-05_speech" && DefaultName("¿¡ — …", now) == "2026-11-29_09-05_speech", "no usable words");
Check(DefaultName(new string('x', 80), now).Length == "2026-11-29_09-05_".Length + 32, "slug cut to 32");
Check(NameError("") is null && NameError("my take 2") is null, "fine names");
foreach (var bad in new[] { "a/b", "a:b", "what?", "CON", "nul", "trailing.", "trailing ", "a\"b" })
    Check(NameError(bad) is not null, $"bad name {bad}");
File.WriteAllBytes(Path.Combine(dir, "take.mp3"), []);
File.WriteAllBytes(Path.Combine(dir, "take (2).mp3"), []);
Check(UniquePath(dir, "take") == Path.Combine(dir, "take (3).mp3") && UniquePath(dir, "new") == Path.Combine(dir, "new.mp3"), "unique path");
Check(ExportError(dir) is null && ExportError(Path.Combine(dir, "made", "deeper")) is null, "creatable folder");
Check(ExportError(@"Q:\no\such\drive") is not null || !Directory.Exists(@"Q:\"), "unwritable folder");
var tone = Enumerable.Range(0, 24000 * 2).Select(i => (float)(0.5 * Math.Sin(i * 2 * Math.PI * 440 / 24000))).ToArray();
var mp3 = Path.Combine(dir, "tone.mp3");
EncodeMp3(tone, 24000, 192, mp3);
using (var r = new Mp3FileReader(mp3)) Check(Math.Abs(r.TotalTime.TotalSeconds - 2) < 0.15, "mp3 length");
var p = Peaks(tone, 90);
Check(p.Length == 90 && p.All(v => v is > 0.4f and <= 0.51f) && Peaks([], 10).All(v => v == 0), "peaks");
Check(Recent(dir, 2).Count == 2 && Path.GetFileName(Recent(dir, 2)[0]) == "tone.mp3" && Recent(Path.Combine(dir, "missing"), 5).Count == 0, "recent");
```

- [ ] **Step 2: Build and run the self-test; expect it to fail at compile (no `TtsStudio`)**

Run: `dotnet build launcher/AgentOrchestrator -c Debug -o .scratch/selftest-bin`, then `.scratch/selftest-bin/"Agent Orchestrator.exe" --self-test`
Expected: build error naming `TtsStudio` members.

- [ ] **Step 3: Implement the members listed under Interfaces in `TtsStudio.cs`, and the setting in `Models.cs`**

Reserved names for `NameError`: `CON PRN AUX NUL COM1–COM9 LPT1–LPT9`, case-insensitive, with or without an extension. Also flag `Path.GetInvalidFileNameChars()` and a trailing dot or space. `EncodeMp3` wraps the samples in a `RawSourceWaveStream` of 16-bit mono PCM at `rate` (clip to ±1). Call `MediaFoundationApi.Startup()` once.

- [ ] **Step 4: Build and run `--self-test`; expect exit 0**

- [ ] **Step 5: Commit** — `TtsStudio: default names, safe file names, unique paths, MP3 export, peaks and recent files, with a self-test`

---

### Task 2: Sidebar groups and the Model Hub rename

**Files:**
- Modify: `launcher/AgentOrchestrator/MainWindow.Sidebar.cs:79-93` (unified branch of `RefreshSidebarList`; add `SidebarGroup(string title)`)
- Modify: every user-visible "Models Hub" string (`grep -rn "Models Hub" launcher/AgentOrchestrator`), including the page title in `MainWindow.ModelHub.cs`
- Create: `launcher/AgentOrchestrator/MainWindow.TtsSmoke.cs`; Modify: `launcher/AgentOrchestrator/App.xaml.cs` (`--tts-smoke`)
- Modify: the full ui-smoke order checks, to the new order: `MainWindow.xaml.cs` ~2532-2533 (`const string top`), ~3186 and ~3247; `MainWindow.Search.cs` ~345; `MainWindow.ModelHub.cs` ~1700 and ~2404

**Interfaces:**
- Produces: `private FrameworkElement SidebarGroup(string title)`, a non-clickable `TextBlock` with `Tag = "GROUP:" + title`, 10.5 px SemiBold capitals in `Muted`, margin like the CHAT header's but lighter.
- Produces: sidebar `Tag`s (smokes find rows by these): `+New,+Search,GROUP:MODEL CONTROL,+Model Hub,+Model Settings,+Remote API,GROUP:CREATOR SUITE,+Images,+Text to Speech,GROUP:INTELLIGENCE LAB,+Skills,+Learning,+Memory & Knowledge,SECTION:CHAT,?,SECTION:CODE`.
- In this task, `+Text to Speech` calls `OpenTts("studio")` and `+Memory & Knowledge` calls `OpenMemoryKnowledge()`. Add both as stubs that open the existing Memory page and do nothing for TTS. Tasks 3 and 4 replace them.

- [ ] **Step 1: Add the `--tts-smoke` mode (`App.xaml.cs` beside `--webapp-smoke`; `internal async Task<bool> TtsSmoke()` in a new `MainWindow.TtsSmoke.cs`). Its first check: the sidebar's tags equal the list above. Change the `top` constant in the full smoke (~2533) to the same list. Run `--tts-smoke`; expect FAIL at that check**
- [ ] **Step 2: Rebuild the unified branch in that order with `SidebarGroup`, rename Models Hub, and update the other order checks to the same order**
- [ ] **Step 3: Build; run `--self-test` (exit 0) and `--tts-smoke` (exit 0)**
- [ ] **Step 4: Commit** — `Sidebar: Model Control, Creator Suite and Intelligence Lab groups; Models Hub is Model Hub`

---

### Task 3: One Memory & Knowledge page

**Files:**
- Modify: `launcher/AgentOrchestrator/MainWindow.LearningPages.cs` (`OpenLearning`, `RenderMemoryPage`, the Knowledge renderer, `LearningShow`)
- Modify: the smokes that open `+Memory` / `+Knowledge` (`MainWindow.xaml.cs` ~3239-3247 `LearningShows(...)`)

**Interfaces:**
- Produces: `private void OpenMemoryKnowledge()` → `OpenLearning("mk")`; page `Tag = "MemoryKnowledgePage"`.
- The page: title `Memory & Knowledge`, intro `What local models know about you, and what your feeds said. Used in chat with models on this PC only, never sent to hosted models.`, then two jump links (`Memory`, `Knowledge`) that `BringIntoView` their section. Then a `Memory` section (display font, 20) with all of today's Memory controls, then a `Knowledge` section with all of today's Knowledge controls.
- The renderers fill two section `StackPanel`s, `_memorySection` and `_knowledgeSection`, instead of calling `LearningShow`. A Memory change redraws only `_memorySection`, and a Knowledge change only `_knowledgeSection`, so the scroll position stays put. The guards `_learningPage != "memory"` / `"knowledge"` become `!= "mk"`.

- [ ] **Step 1: In `TtsSmoke` (and the full smoke's `LearningShows` steps), open `+Memory & Knowledge` and expect both "Never sent to hosted models" and the BBC feed on one page with `Tag == "MemoryKnowledgePage"`; run; expect FAIL**
- [ ] **Step 2: Implement as above. Keep the old Memory/Knowledge test hooks working through the new page**
- [ ] **Step 3: Add to `TtsSmoke`: add a memory item, then check the Knowledge feed rows are the same objects as before (only Memory redrew), and that the page's ScrollViewer offset didn't change**
- [ ] **Step 4: Build; `--self-test` and `--tts-smoke` exit 0**
- [ ] **Step 5: Commit** — `Memory & Knowledge: one page, Memory on top; each part redraws on its own`

---

### Task 4: The web tab host, its bridge, and Settings › Voice leaving

**Files:**
- Create: `launcher/AgentOrchestrator/MainWindow.TtsPage.cs` (`OpenTts`, `CloseTts`, the WebView2 lifetime, the asset origin, theme sync)
- Create: `launcher/AgentOrchestrator/TtsBridge.cs` (the message protocol and command table; it holds no UI)
- Create: `launcher/AgentOrchestrator/web/desktop/tts.html`, `web/desktop/tts.css`, `web/desktop/tts.js`. These are embedded automatically by the existing `web\**` rule; reuse `web/assets/fonts`.
- Modify: `MainWindow.xaml`: add `<Grid x:Name="TtsView" Grid.Column="1" Visibility="Collapsed">` after `ImagesView`. Remove the Settings "Voice" nav `RadioButton` (~1952) and its `StackPanel Tag="Voice"` page (~2260-2324).
- Modify: every `Open*` page method (`OpenLearning`, `OpenImages`, `OpenSkills`, `OpenModelHub`, `OpenRemoteApi`, `OpenWorkerTab`, `ShowView`): add `CloseTts()` to each, and add theirs to `OpenTts`.
- Modify: the user-visible "Settings > Voice" strings, which become "Text to Speech":
  - `MainWindow.Dictation.cs:94,148`, `MainWindow.Call.cs:91`, `MainWindow.SpeakOut.cs:83`, `Chatterbox.cs:352`;
  - `MainWindow.WebVoice.cs:15,131` (→ "on the PC (Text to Speech)");
  - the README's Voice section.
  `MainWindow.Dictation.cs:95` `OpenSettings(VoiceDownloadButton)` becomes `OpenTts("dictation")`.
- Modify: the code that builds the old Settings Voice controls: `BuildSpeakOut`, `BuildTtsModels`, `BuildChatterbox`, `BuildChatterboxVoices`, the microphone box, and the Voice settings handlers in `MainWindow.Voice.cs`, `MainWindow.SpeakOut.cs` and `MainWindow.ChatterboxVoices.cs`.
  - Keep their non-UI logic, because Tasks 6-7 call it through the bridge.
  - Delete only the WPF control building, once nothing references it.
  - Anything kept for later is marked `// TtsBridge`.

**Interfaces:**
- Produces in C#: `private void OpenTts(string tab = "studio")`, `private void CloseTts()`. `TtsBridge` has `void Register(string cmd, Func<JsonElement, Task<object?>> handler)` and `void Push(string evt, object data)`.
- The protocol is JSON over `CoreWebView2.PostWebMessageAsJson` / `WebMessageReceived`:
  - page → C#: `{ "id": n, "cmd": "...", "args": {...} }`
  - C# → page reply: `{ "id": n, "ok": true, "result": ... }` or `{ "id": n, "ok": false, "error": "message to show" }`
  - C# → page event: `{ "event": "...", "data": ... }`
  - A handler's exception becomes `ok:false` with its message. Unknown commands give `ok:false, error:"unknown command <cmd>"`.
- Produces in JS: `tts.js` defines `call(cmd, args) → Promise` (rejects with the error text) and `on(evt, fn)`, which the later tasks use in the same file.
- Origin: the WebView2 serves `https://ao-tts.local/<path>` from the embedded `web/<path>`, through `CoreWebView2.AddWebResourceRequestedFilter` and `WebServer.Asset(path)`. There is no HTTP port and no network. It navigates to `https://ao-tts.local/desktop/tts.html#<tab>`. `NavigationStarting` cancels every other origin, and new windows are denied.
- Lifetime:
  - The WebView2 is created on the first `OpenTts`, with its own `UserDataFolder` `<DataRoot>\tts-web`.
  - `CloseTts` hides it and starts a timer, `internal TimeSpan TtsIdle = TimeSpan.FromSeconds(60)`. If the tab isn't reopened in that time, the WebView2 is disposed and `TtsView` emptied. Reopening sooner reuses it.
  - If the WebView2 runtime is missing, `TtsView` shows a WPF message saying so.
- Theme: on load and on every `ApplyTheme`, C# pushes `{event:"theme", data:{ side, main, field, raised, line, text, muted, accent, accent2, onaccent, dark }}`. The values are read from the current DynamicResources as `#rrggbb`, and the page sets them as CSS variables. The page never hard-codes a colour.
- Commands in this task: `ping → "pong"`.
- Page shell, as in `docs/concepts/tts-tab-concept.html`: the title `Text to Speech` + a `TTS` tag, the intro, and the sub-tab strip (`Studio`, `Voices`, `Reading & playback`, `Dictation`) bound to the hash. Each panel shows "Coming in the next step" until Tasks 5-7 fill it.

- [ ] **Step 1: In `TtsSmoke`, write these checks:**
  - click `+Text to Speech` → `TtsView` is visible, and its page answers `ping` within 10 s (through `ExecuteScriptAsync`);
  - an unknown command → `ok:false`;
  - switch the theme → the page's computed `--main` equals the new theme's colour;
  - `CloseTts` with `TtsIdle = 0` → the WebView2 is disposed;
  - the Settings window has no "Voice" tab;
  - with no speech model, the mic toast reads "Download the speech model in Text to Speech" and `TtsView` shows `#dictation`.
  Update the full smoke's dictation check the same way (not run). Run `--tts-smoke`; expect FAIL.
- [ ] **Step 2: Implement the host, bridge, shell page, XAML removal and string changes**
- [ ] **Step 3: Build; `--self-test` and `--tts-smoke` exit 0. Full-smoke checks that drove the old Settings Voice controls are rewritten in Tasks 6-7. If one no longer compiles, replace its body with `return Fail("moved to the TTS web tab: Task 6|7")` and list it in the report**
- [ ] **Step 4: Commit** — `Text to Speech: a web tab in the window (its own WebView2, bridge and theme), and Settings › Voice leaves`

---

### Task 5: Studio (web)

**Files:**
- Modify: `web/desktop/tts.html|css|js` (the Studio panel)
- Create: `launcher/AgentOrchestrator/MainWindow.TtsStudio.cs` (the `studio.*` commands and the playback engine)
- Modify: `MainWindow.TtsSmoke.cs`

**Interfaces:**
- Consumes:
  - Task 1's `TtsStudio.*` and `AppSettings.TtsStudio`, and Task 4's `TtsBridge`;
  - `SpeechText.Sentences`, `VoiceReader(voice, kokoro, chatterbox).Read(sentence, speed, ct)` (Kokoro and Chatterbox with the stand-in fallback and `Note`), `SpeechPlayer.OutputDevice(TtsSettings)`, `ChatterboxVoice`, `Tts.Rate`.
- Test seams: `internal Func<string, VoiceChoice, float, CancellationToken, float[]>? _studioKokoro` and `internal ChatterboxSeam? _studioChatterbox` (null means the real engines).
- Commands (args → result):
  - `studio.voices {engine}` → `[{ id, name, speed?, ex?, cfg?, temp? }]`, current first.
  - `studio.speak {text, voice, engine, speed?, ex?, cfg?, temp?}` → `{ seconds }` when the take is complete. While it runs it pushes `studio.progress {i, n}`, `studio.playing {pos, dur}` about 10×/s, and `studio.note {text}` on a fallback.
  - `studio.stop`, `studio.play`, `studio.pause`, `studio.seek {pos}`, `studio.peaks {bars}` → `float[]`.
  - `studio.export {text, name, folder, kbps, openAfter}` → `{ path }`. It refuses with the `NameError`/`ExportError` text, and generates first when there's no take or the take's text differs.
  - `studio.defaultName {text}` → the string. `studio.nameError {name}` → a string or null.
  - `studio.browse` → the chosen folder or null (`Microsoft.Win32.OpenFolderDialog`; saved). `studio.openText` → the contents of a .txt/.md, or null.
  - `studio.recent` → `[{ name, path, seconds }]`. It catches IO errors and returns `[]` (Task 1's deferred minor). `studio.playFile {path}`, `studio.openFolder`.
  - `studio.saveVoice {...}`: Kokoro writes `TtsSettings.Speed`; Chatterbox writes that voice's three values.
  - `studio.settings` → `AppSettings.TtsStudio` + the default folder. `studio.setSettings {folder?, kbps?, openAfter?}`.
- Page: exactly the concept's Studio.
  - The composer: counts and the estimate (2.6 words/s ÷ speed), Open text file, Clear, and Speak (Ctrl+Enter).
  - Read-along with the current sentence highlighted.
  - A player with a waveform that seeks on click.
  - The Export card, with:
    - the name pre-filled and kept live until the user edits it, plus `.mp3` and the error line;
    - the folder, Browse… and Use the default folder;
    - Quality 128/192/320, After saving, the full target path, and Export MP3.
  - The Voice card: the engine switch, the voice list, sliders, Reset, Save to this voice / Save as the reading speed, and the link to Voices.
  - Recent exports.
- Behaviour:
  - Synthesis runs on a background task with a `CancellationTokenSource`.
  - Playback goes through one `WaveOutEvent` on `OutputDevice(TtsSettings)`, with `SentencePauseMs` and `Volume`. The first sentence plays as soon as it's ready.
  - Chat read-aloud starting, a call starting, or the WebView2 being disposed stops the Studio's playback. The take is kept, so Play resumes it.

- [ ] **Step 1: Write these checks in `TtsSmoke`. They drive the page's `call(...)` through `ExecuteScriptAsync`, with `_studioKokoro` returning 0.2 s of tone per sentence:**
  - 3 sentences → `seconds` ≈ 3×0.2 + 2 pauses, and the page status starts `Ready:`;
  - export twice with the default name → the second file ends ` (2).mp3`, both are in `<data>\TTS_Output`, and `studio.recent` has 2;
  - name `a/b` → `ok:false` with the `NameError` text, and no file;
  - edit the text, then export → it generates again (the stub's call count goes up);
  - `studio.stop` mid-generation (a stub that blocks until cancelled) → it resolves within 1 s, and the next speak works;
  - Chatterbox with `_studioChatterbox` throwing → it reads with the stand-in, and a `studio.note` event arrives;
  - a folder under a file → `ok:false` with the `ExportError` text.
  Run; expect FAIL.
- [ ] **Step 2: Implement the commands and the panel**
- [ ] **Step 3: Build; `--self-test` and `--tts-smoke` exit 0**
- [ ] **Step 4: Commit** — `Text to Speech Studio (web): type, hear it in your voices, export MP3s`

---

### Task 6: Reading & playback and Dictation (web)

**Files:**
- Modify: `web/desktop/tts.*` (two panels)
- Create: `launcher/AgentOrchestrator/MainWindow.TtsSettingsBridge.cs`
- Modify: `MainWindow.TtsSmoke.cs`, and the full smoke's speak-out and microphone checks (rewritten to drive the bridge; same assertions, not run)

**Interfaces:**
- Commands:
  - `reading.get` → every `TtsSettings` field the old Speech output page showed: engine, voice, speed, volume, pauseMs, device, skipCode, readHeadings, tableSummary, readThinking, maxChars, autoRead, callBargeIn and workerVoices. Plus `speakers`, `voices: [{id,name}]` and `workers: [{role, voice}]`.
  - `reading.set {field, value}`: validated as the old controls did (MaxChars is clamped by its setter; a non-number is refused). It saves through the app's settings save and takes effect live, as before.
  - `reading.changed` is an event, pushed when the app changes these settings elsewhere.
  - `reading.test {text?}` reads a sample.
  - `dictation.get` → `{ model: { ready, size, status, downloading, progress }, mics, mic }`.
  - `dictation.download`, `dictation.cancel`, `dictation.delete`, `dictation.setMic {name}`, with `dictation.progress` events.
- Page: the concept's two panels, with every row the old Settings Voice page had.

- [ ] **Step 1: In `TtsSmoke`:**
  - each `reading.set` field round-trips through `AppSettings` re-read from disk;
  - maxChars `"abc"` → `ok:false`;
  - `dictation.get` shows `ready:false`;
  - `dictation.setMic {"Windows default"}` persists.
  Run; expect FAIL.
- [ ] **Step 2: Implement both panels and commands; rewrite the full smoke's checks for them**
- [ ] **Step 3: Build; `--self-test` and `--tts-smoke` exit 0**
- [ ] **Step 4: Commit** — `Text to Speech (web): Reading & playback and Dictation`

---

### Task 7: Voices (web): Kokoro and Chatterbox

**Files:**
- Modify: `web/desktop/tts.*` (the Voices panel)
- Create: `launcher/AgentOrchestrator/MainWindow.TtsVoicesBridge.cs`
- Modify: `MainWindow.TtsSmoke.cs`, and the full smoke's Kokoro-build, custom-voice and Chatterbox-voice checks (rewritten to the bridge; same assertions, not run)

**Interfaces:**
- Kokoro:
  - `kokoro.builds` → `[{ id, name, size, downloaded, inUse, downloading, progress }]`.
  - `kokoro.download {id}`, `kokoro.cancel`, `kokoro.delete {id, confirmed}` (the page asks first, as the app does today), `kokoro.use {id}`, with `kokoro.progress` events.
  - `kokoro.library {q}` → `[{ id, desc }]`. `kokoro.play {voice}`, `kokoro.useVoice {voice}`.
  - `blend.list`, `blend.play {parts:[{voice,weight}]}`, `blend.save {name, parts}`, `blend.delete {name}`.
- Chatterbox:
  - `cb.state` → `{ installed, size, device, error, installing, progress }`. `cb.install`, `cb.cancel`, `cb.uninstall {confirmed}`, with `cb.progress` events.
  - `cb.voices` → `[{ name, ex, cfg, temp, fallback }]`. `cb.preview {name}`, `cb.delete {name, confirmed}`.
  - These three return `{ clipId, seconds, peaks }`:
    - `cb.clipFromFile` (a C# picker; any audio file NAudio reads; test seam `internal string? _cbPickFile`);
    - `cb.recordStart`/`cb.recordStop` (the C# microphone as today, with `cb.level` events);
    - `cb.clipFromVoice {name}`.
  - `cb.playSelection {clipId, start, length}`, `cb.previewDraft {clipId, start, length, ex, cfg, temp}`.
  - `cb.save {clipId, start, length, name, fallback, ex, cfg, temp, editing?}`, under today's rules: 5–20 s, a 24 kHz mono WAV in `chatterbox\voices`, and unique names.
- Page: the concept's Voices panel, with every section. Add a voice shows a clip waveform with a draggable selection for Start/Length.

- [ ] **Step 1: In `TtsSmoke`:**
  - `kokoro.builds` shows both builds not downloaded;
  - `blend.save` then `blend.list` round-trips, and a duplicate name is refused;
  - `cb.state` shows not installed;
  - a generated 10 s WAV through `cb.clipFromFile` → `cb.save` makes a voice that `cb.voices` lists;
  - a 3 s selection is refused with the length message.
  Run; expect FAIL.
- [ ] **Step 2: Implement the panel and commands; rewrite the full smoke's checks for them**
- [ ] **Step 3: Build; `--self-test` and `--tts-smoke` exit 0. `grep` finds no reference to the deleted WPF Voice controls**
- [ ] **Step 4: Manual check for the reviewer: every theme, and all four sub-tabs against `docs/concepts/tts-tab-concept.html`**
- [ ] **Step 5: Commit** — `Text to Speech (web): Voices (Kokoro builds, blends, library; Chatterbox install and voices)`
