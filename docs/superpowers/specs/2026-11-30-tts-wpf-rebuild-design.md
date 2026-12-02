# Text to Speech tab: rebuild in WPF (short design)

Approved by the user 2026-11-30 ("Approve, build it").

## Why
The web Text to Speech tab (WebView2 page + JSON bridge, merged in 1f26d60) made Agent Orchestrator climb from about
250 MB to 400+ MB in Task Manager after using it: the Edge helper processes that host the page count under the app.
The user wants the tab in plain WPF instead. The web build is kept on branch `tts-web` (f07e342) for later.

## Goals
- Same tab, same place: "Text to Speech" in the Creator Suite sidebar group, four sub-tabs (Studio, Voices,
  Reading & playback, Dictation), themed with the app's existing WPF themes and laid out after
  `docs/concepts/tts-tab-concept.html`.
- Every feature and setting the web tab has today, and every rule added during its build (refused during calls,
  Studio stops when a model is deleted or Chatterbox uninstalled, confirms before deletes, download ready/failed toasts,
  100,000 character cap, MP3 export never overwrites and cleans up partial files).
- No WebView2 is created for this tab.

## Non-goals
- No change to the sidebar groups, the Memory & Knowledge page or Model Hub naming (they are WPF already).
- No change to settings formats in `%APPDATA%\Agent Orchestrator`.
- The seven-web-tabs project is on hold.

## Approach (the one sensible way)
- Voices, Reading & playback, Dictation: restore the WPF controls deleted in 487209e (from `487209e^`), moved from
  Settings into the new page, and call today's logic (the "do-it" methods and guards) rather than the old code paths.
- Studio: new WPF panel on the existing engine (`TtsStudio.cs`, the Studio logic in `MainWindow.TtsStudio.cs`).
- Remove the web host for this tab: the WebView2, `web/desktop/tts.*`, the `ao-tts.local` origin and its
  idle-dispose/forwarding code. (Controller's call: the bridge's command handlers hold the tested guards, confirms and
  refusals, so `TtsBridge` stays as an in-process command table the WPF page calls; no WebView is involved.) Keep the WebView2 package version and target framework (the in-app Browser and
  Terminal use them).
- `--tts-smoke` drives the WPF controls instead of the bridge, keeping the same checks.

Rejected: keeping the web tab but disposing the WebView2 sooner — it still costs the helper processes every visit.

## Left to the builder
Control-by-control layout within the concept's look; how refresh-on-change is wired (the same triggers the bridge
pushes on today).
