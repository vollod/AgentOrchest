# Remote Chats Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** From any of Jordan's PCs, start and use chats and code chats that run on another of his PCs, in the desktop's own
chat view, fully linked with the phone, with every slash command working remotely.

**Architecture:** The desktop becomes a client of the other PCs' existing phone web API (`https://<MagicDNS>/api/...`
via `tailscale serve`, Tailscale identity only). A new `RemoteApi` client wraps it; the sidebar merges every reachable
PC's chat list; a remote chat feeds the host's SSE events into the chat view's existing `@@AO` event path through a
remote-turn mode. The host side changes only where the spec requires: slash commands accepted remotely, and a command
catalog endpoint.

**Tech Stack:** C# / .NET 8 WPF (launcher/AgentOrchestrator), the existing WebServer/web API, Segoe Fluent Icons.

**Spec:** docs/superpowers/specs/2026-12-01-remote-chats-design.md

## Global Constraints

- No new ports, listeners, keys or pairing: only the existing web API over `tailscale serve`, authenticated by Tailscale
  identity (WebServer.cs gate, `Tailscale.State.OwnerOrigins`).
- A chat is stored only on the PC it runs on; other PCs never write a copy to disk (offline cache is in memory only).
- Like the phone: a remote turn runs in the host's own chat slot (`RemoteSend`), the host's window switches to it, one
  chat runs at a time on that PC. A 409 from the host is shown to the remote user as the host's own message.
- A PC is a valid host only while its phone web app is on; the feature never turns it on.
- The phone app keeps working unchanged except where Task 1 extends it.
- Every remote chat shows the strip "Running on <PC name>: files and tools are that PC's".
- The "Runs on" picker resets to This PC for every new chat.
- Jordan is using Strata: building and smoke runs are fine; never quit, publish or restart the running app, and never
  start or stop Strata, until Jordan says so.
- Checks per memory "Minimal testing": the narrowest smoke that proves the task, run minimized behind other windows.

## Review Focus

1. **The host is mid-reply or has a dialog open** when a remote message arrives: the remote user sees the host's 409
   reason in the chat, the message stays in their composer. (Task 5 test.)
2. **The host goes offline mid-stream** (Tailscale drop, app quit): the remote chat shows "<PC> is offline", greys the
   composer, and resumes streaming with a fresh history fetch when the PC is back. (Task 5 test.)
3. **The same chat open on the host, a remote desktop and the phone at once:** all three show the same deltas live; Stop
   from any one stops it for all. (Task 5 test, two subscribers.)
4. **A local and a remote chat with the same id** (or two hosts with the same id): rows, open state and unread dots are
   keyed on (PC, id), never id alone. (Task 3 test.)
5. **A slash command whose result today is a host dialog or window**, sent remotely: the remote side gets the result in
   the chat; nothing modal is left open on the host. (Task 1 test.)

---

### Task 1: Host accepts every slash command remotely, and publishes its catalog

**Files:**
- Modify: `launcher/AgentOrchestrator/MainWindow.Remote.cs:91-92` (drop the slash refusal)
- Modify: `launcher/AgentOrchestrator/MainWindow.SkillComplete.cs` (`Commands`, `RunLocalCommand`)
- Modify: `launcher/AgentOrchestrator/MainWindow.WebApp.cs` (route `GET /api/commands`; WebAppSmoke line ~1262)
- Modify: `launcher/AgentOrchestrator/web/js/` composer (slash autocomplete from `/api/commands`)

**Interfaces:**
- Produces: `GET /api/commands` → `{ commands: [{ name, help, args: [{ name, help }] }], skills: [{ name, help }] }`
  (the host's `Commands` plus its skills, as its own autocomplete shows them).
- Produces: `/api/send` with any slash command → handled by `SendOrQueue`/`RunLocalCommand` exactly as typed at the PC.

- [ ] **Step 1: Change the WebAppSmoke expectation** (spec change, quoted in the spec's slash-commands line): the
  `/ponytail ultra` send now returns 200 and sets `_settings.Ponytail == "ultra"`; then send `/ponytail` (off) to
  restore. Add: `GET /api/commands` lists `ponytail` with its args.
- [ ] **Step 2: Run** `"Agent Orchestrator.exe" --webapp-smoke` (minimized) → expect FAIL on the new checks.
- [ ] **Step 3: Implement.** Remove the refusal; add `WebCommands()` for the route. Audit every entry of `Commands`:
  any that opens a dialog/window on the host instead posts its result as a chat notice when the send came from
  `RemoteSend` (a `bool remote` flag threaded to `RunLocalCommand`). List the commands changed in the commit message.
  Add a WebAppSmoke check for one such command: after a remote send, no `DialogShell` is open and the notice is in the
  conversation.
- [ ] **Step 4: Phone autocomplete:** the phone composer's `/` menu reads `/api/commands` of the PC it talks to.
- [ ] **Step 5: Run** `--webapp-smoke` → exit 0. Negative gate: restore the refusal line, rerun, expect FAIL; restore.
- [ ] **Step 6: Commit** "Remote slash commands: every command works from another PC and the phone".

### Task 2: `RemoteApi`, the client for another PC's web API

**Files:**
- Create: `launcher/AgentOrchestrator/RemoteApi.cs`
- Modify: `launcher/AgentOrchestrator/MainWindow.WebApp.cs` (move the private `SseClient` (line ~856) to its own file
  `SseClient.cs` as `internal`, unchanged behaviour, so RemoteApi reuses it)
- Test: `launcher/AgentOrchestrator/MainWindow.RemoteChats.cs` (`RemoteChatsSmoke`, new flag `--remote-smoke` in
  App.xaml.cs beside `--webapp-smoke`)

**Interfaces:**
- Produces: `sealed record RemotePc(string Name, string DnsName, bool Online, bool Self)`;
  `Task<IReadOnlyList<RemotePc>> RemotePcsAsync()` on MainWindow (the logic of `WebPcs`, typed; `WebPcs` maps from it).
- Produces: `sealed class RemoteApi(Uri baseUri, HttpClient http)` with
  `Task<JsonObject> ConversationsAsync(CancellationToken)`, `Task<JsonObject> ConversationAsync(string id, CancellationToken)`,
  `Task<(int Status, JsonObject Body)> SendAsync(string id, string text, IReadOnlyList<string> uploadedFiles, CancellationToken)`,
  `Task<IReadOnlyList<string>> UploadAsync(string localPath, CancellationToken)` (→ `/api/upload`),
  `Task StopAsync(string id, CancellationToken)`, `Task<(int, JsonObject)> CodeNewAsync(string folder, CancellationToken)`,
  `Task<JsonObject> CommandsAsync(CancellationToken)`, `Task<JsonObject> ComposerAsync(CancellationToken)`,
  `Task<(int, JsonObject)> SetComposerAsync(JsonObject, CancellationToken)`, `Task<JsonObject> DirsAsync(string path, CancellationToken)` (→ `/api/fs/dirs`),
  `Task AnswerAsync(JsonObject, CancellationToken)` (→ `/api/answer`), code-chat getters for `/api/code/{id}` and its
  files/diff/changes/runlog, and `IAsyncEnumerable<JsonObject> EventsAsync(string id, CancellationToken)` (SSE, `ping` dropped).
  `RemoteApi.For(RemotePc pc)` builds `https://{pc.DnsName}/`. Errors surface as `RemoteUnavailableException` (network,
  timeout) vs a status code (host refusal).

- [ ] **Step 1: Write `RemoteChatsSmoke` part 1:** point a `RemoteApi` at the smoke's loopback WebServer (as WebAppSmoke
  does) and assert: conversations lists a chat made by `RemoteSend`; `SendAsync("", "Count to three")` returns an id;
  `EventsAsync` yields `hello` then a `delta`; `StopAsync` ends the turn; `CommandsAsync` contains `ponytail`; a dead
  base URI throws `RemoteUnavailableException` within 3 s.
- [ ] **Step 2: Run** `--remote-smoke` → FAIL (no RemoteApi).
- [ ] **Step 3: Implement** RemoteApi and the SseClient move; the probe timeout stays 3 s, streams have none.
- [ ] **Step 4: Run** `--remote-smoke` and `--webapp-smoke` → both exit 0.
- [ ] **Step 5: Commit** "RemoteApi: the desktop's client for another PC's web API".

### Task 3: One chat list across PCs, with server tags and filter chips

**Files:**
- Modify: `launcher/AgentOrchestrator/MainWindow.Sidebar.cs` (`ChatRow` ~line 287, the list build)
- Create: `launcher/AgentOrchestrator/MainWindow.RemoteList.cs`

**Interfaces:**
- Consumes: `RemotePcsAsync`, `RemoteApi.ConversationsAsync`.
- Produces: `readonly record struct ChatKey(string Pc, string Id)` (Pc = "" for this PC); `RemoteEntry(RemotePc Pc, Entry Entry, bool Busy)`;
  `_remoteLists: Dictionary<string, (DateTime Fetched, IReadOnlyList<RemoteEntry> Items, bool Online)>` (memory only);
  `string _pcFilter` ("" = All, "self", or a DnsName).

- [ ] **Step 1: Smoke part 2:** with a fake PC list (two fake hosts served by stub `RemoteApi`s) assert: rows for both
  hosts appear with the server tag and PC name; a remote entry whose id equals a local one renders as a separate row
  and opening one never highlights the other (Review Focus 4); chip "This PC" hides remote rows; an offline host's rows
  are greyed with tooltip "<PC> is offline"; a busy remote entry shimmers like a local working one.
- [ ] **Step 2: Run** `--remote-smoke` → FAIL.
- [ ] **Step 3: Implement.** Refresh each reachable PC's list on app focus, on sidebar open, and every 5 s while the
  window is visible and not minimized; stop otherwise. Tag: a Segoe Fluent glyph that reads as stacked server units
  (or a Path in the same 1 px line style if no glyph fits), at the row glyph's 11 px / 0.7 opacity, then the PC name in
  the muted brush. Chips above the list in the existing chip style: All, This PC, one per PC.
- [ ] **Step 4: Run** `--remote-smoke` → exit 0; `--ui-smoke` sidebar section still passes.
- [ ] **Step 5: Commit** "Sidebar: every PC's chats in one list, tagged by PC".

### Task 4: "Runs on" picker for new chats and code chats

**Files:**
- Modify: the New chat / New code chat buttons' XAML and handlers (MainWindow.xaml, MainWindow.Chat.cs, MainWindow.Code.cs)
- Modify: `launcher/AgentOrchestrator/MainWindow.RemoteList.cs`

**Interfaces:**
- Consumes: `RemotePcsAsync`, `RemoteApi.DirsAsync`, `RemoteApi.CodeNewAsync`.
- Produces: `RemotePc? _runsOn` (null = This PC), reset to null after each new chat starts;
  `Task OpenRemoteChatAsync(ChatKey key)` (Task 5 implements the view; this task calls it).

- [ ] **Step 1: Smoke part 3:** the picker lists This PC plus online PCs (offline ones absent); choosing a PC then New
  chat opens an empty remote chat whose first send creates it on that host; the picker is back on This PC afterwards;
  New code chat on a PC opens a folder browser fed by `/api/fs/dirs` of that host, and the chosen folder reaches
  `CodeNewAsync`; the host's refusal of a folder (workflow root) shows its error.
- [ ] **Step 2: Run** → FAIL. **Step 3: Implement.** **Step 4: Run** → exit 0.
- [ ] **Step 5: Commit** "New chat: choose the PC it runs on".

### Task 5: The remote chat view (chats)

**Files:**
- Create: `launcher/AgentOrchestrator/MainWindow.RemoteChat.cs`
- Modify: `launcher/AgentOrchestrator/MainWindow.xaml.cs` (`DrainLines` ~378-443), `MainWindow.Chat.cs` (turn state:
  `_chatBusy`, `_turn`, `_reply`, `SendOrQueue`, Stop)

**Interfaces:**
- Consumes: `RemoteApi` (Task 2), `ChatKey` (Task 3), `OpenRemoteChatAsync` (Task 4).
- Produces: `RemoteChat? _remote` (the open remote chat: its `RemotePc`, `RemoteApi`, conversation id, the event pump's
  CancellationTokenSource). While `_remote` is set: history comes from `ConversationAsync`; the event pump reads
  `EventsAsync` and enqueues each engine event as an `@@AO {json}` line into `_lines`; busy comes from `hello`/`state`/
  `done`, never from a local process; Send goes to `SendAsync` (attachments via `UploadAsync` first); Stop goes to
  `StopAsync`; composer chips read and write `ComposerAsync`/`SetComposerAsync`; `/` autocomplete reads `CommandsAsync`;
  permission prompts answer through `AnswerAsync`. Nothing is written to this PC's `_store`.

- [ ] **Step 1: Smoke part 4** (Review Focus 1-3): open a host chat remotely, send, see deltas rendered in the chat
  view and the "Running on <PC>…" strip; a second subscriber (the phone's stream) receives the same deltas; Stop from the
  remote ends it for both; with the host's `DesktopDialogOpen` true, a send shows the host's 409 text and the message
  stays in the composer; killing the stub host mid-stream shows "<PC> is offline" and greys the composer, and bringing it
  back resumes with a fresh history fetch; `_store` on the viewing PC is unchanged throughout.
- [ ] **Step 2: Run** → FAIL. **Step 3: Implement.** **Step 4: Run** `--remote-smoke`, `--webapp-smoke` → exit 0.
- [ ] **Step 5: Commit** "Remote chats: open and use another PC's chat in the chat view".

### Task 6: Remote code chats

**Files:**
- Modify: `launcher/AgentOrchestrator/MainWindow.RemoteChat.cs`, the code view's files/changes/diff/run-log panels
  (MainWindow.Code.cs and neighbours)

**Interfaces:**
- Consumes: Task 5's `RemoteChat`; `RemoteApi` code getters.
- Produces: the code view's panels read from the host while `_remote` is a code chat; editing a file in the remote code
  view is not offered (read-only panels, as the phone's).

- [ ] **Step 1: Smoke part 5:** a remote code chat shows the host's files list, a diff and the run log from the stub
  host; a run's live events stream into the view; the strip shows.
- [ ] **Step 2: Run** → FAIL. **Step 3: Implement.** **Step 4: Run** → exit 0.
- [ ] **Step 5: Commit** "Remote code chats: files, changes and run log from the host".

### Task 7: Real two-PC check (manual, with Jordan)

- [ ] Only once Jordan says Strata use is done: publish, then on the second PC start a chat on the main PC, ask it to
  move a file on the main PC into the cloud folder, watch the same reply on the phone, and stop a reply from the phone.
  Report what was seen; anything that failed goes back to its task.
