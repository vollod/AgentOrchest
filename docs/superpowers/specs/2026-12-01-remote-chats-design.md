# Remote chats: run a chat on another of your PCs from the desktop app

Approved direction: 2026-12-01 (Jordan: "Let's go with A."). This document awaits approval.

## Intent

From any of Jordan's PCs running Agent Orchestrator (AO), start and use chats and code chats that run entirely on another
of his PCs: that PC's models, tools and files. The desktop app works the way the phone web app already does, so that, for
example, from the second PC he can ask AO to move a file on the main PC into a cloud folder, or the other way round.

It is a permanent part of the app, not something turned on per chat or per session (unlike Claude's remote sessions).

## Goals

- **Start a chat or code chat on another PC** from the desktop, with a "Runs on" PC picker next to New chat and New code
  chat. It defaults to This PC. The choice is fixed for the life of the chat.
- **Use a remote chat exactly like a local one** in the desktop's own chat view: streaming markdown, tool cards,
  attachments, Stop, queued messages, history. Code chats also get their files, changes, diff and run log panels.
- **One chat list.** The sidebar lists this PC's chats and every reachable PC's chats together. A chat that lives on
  another PC carries a tag: a server icon (in the spirit of svgrepo.com/svg/265327/server, drawn in the app's thin-line
  Fluent style) plus the PC's name. Filter chips above the list: All, This PC, then one per PC.
- **Always clear where it runs.** A remote chat shows a thin header strip: "Running on <PC name>: files and tools are
  that PC's".
- **Symmetric.** Every PC can host chats for every other PC; there is no "main PC only" rule.

## Non-goals

- Moving or copying a chat from one PC to another.
- Running several chats at once on one PC (Jordan chose the phone's one-at-a-time behaviour).
- Remote terminal, browser, image generation, TTS or Strata control from the desktop (the phone covers some of these).
- Access for anyone but Jordan's own Tailscale account, or over the public internet.

## Anti-goals (failure even if it technically works)

- A file or tool action happening on a PC the user didn't expect. Where a chat runs must always be visible.
- Remote chats looking or behaving like a separate, bolted-on app.
- Two PCs writing the same conversation file. A chat is stored only on the PC it runs on; other PCs only view it.
- Weakening the PCs' existing security: no new keys, open ports or listeners beyond what the phone app already uses.

## Constraints (from the code today)

- **The link already exists.** Each PC publishes its web app/API with `tailscale serve` (https://<MagicDNS name>/,
  tailnet only). A request is accepted only with the Tailscale identity of the PC's own account; the CSRF gate already
  allows the account's other Windows PCs (`Tailscale.State.OwnerOrigins`). `ProbeHello` (MainWindow.WebApp.cs) already
  calls another PC's `/api/hello`. Remote chats use this link and this authentication only.
- **The API already exists.** `GET /api/conversations`, `POST /api/send` (empty id creates a chat), `POST /api/code/new`,
  `GET /api/conversation/{id}`, `GET /api/conversation/{id}/events` (SSE carrying the engine's raw `@@AO` events plus
  `hello`/`state`/`saved`/`resync`/`ping`), `POST /api/stop`, and the code-chat endpoints (`/api/code/{id}` files, diff,
  changes, runlog). Extend these where the desktop needs more; don't build a second API.
- **The seam in the desktop.** The chat view is driven by `@@AO` event lines in `_lines` (DrainLines in
  MainWindow.xaml.cs). The SSE stream carries the same events, so a remote chat feeds that same path. The catch: turn
  state (`_chatBusy`, `_turn`, `_reply`, `RunningId`, `_chatProcess`) assumes a local orchestrator.py process. The chat
  view needs a remote-turn mode whose busy/reply lifecycle comes from the stream (`hello`, `state`, `done`).
- **Which PCs.** The PC list is computed from `tailscale status` (the account's online Windows PCs, as `WebPcs`/
  `MonitoredPcs` do), filtered to PCs whose AO answers `/api/hello`. There is no stored pairing list and none is added.
- **The host PC's AO must be running** (the tray is enough). Its settings decide the models, workers, effort and tools a
  remote chat uses.
- **Storage.** Conversations stay in the host's `%APPDATA%\Agent Orchestrator\conversations\` (ConversationStore has no
  locking and assumes one writer: the host's app).

## Approaches considered

- **A. Native (chosen).** Remote chats render in the desktop's own chat view, fed by the host's event stream. Feels like
  part of the app; costs a remote-turn mode in the chat view and remote versions of the code-chat panels.
- **B. Embedded phone app.** A WebView2 panel showing the host's phone app for that chat. Everything works at once, but it
  looks and behaves like the phone inside the desktop: the bolted-on feel the anti-goals rule out.
- **Staging (part of A).** Regular chats first, code chats second, each its own deliverable.

## How it behaves (decided)

- **Like the phone (Jordan):** "like the phone is fine." A remote turn runs in the host's own chat slot, as phone sends
  do today: the host's window switches to that chat, and one chat runs at a time on that PC.
- **Fully linked (Jordan):** "I'd rather have them fully linked so if I am remote the chats are easily visible and
  accessible from either a remote PC or the phone at all times, displaying output to both the phone and remote pc so I
  know what's actively working, anywhere at any time." Every chat on every PC is visible from every other PC and the
  phone. A running reply streams live to every viewer at once (the host, any remote desktop, the phone), and the chat
  list shows which chats are running on which PC. A message or Stop from any viewer acts on the same chat.

- The "Runs on" picker lists This PC and each reachable PC by its Tailscale name. *My call:* it resets to This PC for each
  new chat rather than remembering the last one, so a file action never lands on another PC by habit.
- *My call:* attachments picked on this PC are uploaded with the message, as the phone does; the chat works on the host's
  copy.
- *My call:* when a PC goes offline, its chats stay in the list from the last fetch, greyed, with "<PC name> is offline";
  opening one shows its last-fetched history read-only. They update when the PC is back.
- Stop, queue and the rest act on the host, exactly as on the phone.
- *My call:* the composer's options on a remote chat (effort, worker, search/tools/vision, skills) are the host's, read
  and changed through the host as the phone does (`WebComposer`); a change applies on the host.
- **Slash commands (Jordan):** "I want to be able to use any slash command available on whatever PC the chat is running
  from, including the phone." Every slash command the host has works from a remote desktop and from the phone, with the
  host's autocomplete list. Today the host refuses all but `/image` and `/compact` remotely; that rule goes. A command
  whose result today is a window on the host answers in the chat instead, so the remote side sees it (the builder lists
  which commands need this).
- *My call:* a remote code chat picks its project folder with a folder browser of the host (a new folder-listing
  endpoint), and the host's permission prompts are answered from the desktop the way the phone answers them.
- *My call:* the sidebar keys chats on (PC, id). An offline PC's chats are remembered in memory only (no disk copy).
- *My call:* a PC is a valid host only while its phone web app is on (the same switch and `tailscale serve`); a PC with
  it off isn't listed. The feature doesn't force it on.
- *My call:* running/unread markers for remote chats update with the list refresh (seconds, while the app is visible);
  the open chat streams live.

## Left to the builder

- How the chat view's remote-turn mode is structured, and how much of the local turn code it shares.
- Refresh cadence for remote chat lists (on open, on focus, on a slow timer), within "no polling while nothing is shown".
- The server icon's exact drawing, matching the Fluent line icons at the chat-list glyph size (11 px, 0.7 opacity) and
  the filter chips' style.
- Any API additions needed for parity (for example a code-chat send/stop path), keeping the phone app working unchanged.
