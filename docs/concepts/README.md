# Concepts

Clickable design concepts for Agent Orchestrator. Open the HTML files in a browser; none of them is a working app.

- `tts-tab-concept.html`: the Text to Speech tab, in the newest style, approved by the user. The other concepts follow its look.
- `desktop/`: the full desktop concept, one page per tab. To open it, open `desktop/index.html` in a browser (routes are `#chat`, `#tts`, `#settings`, and so on; the six theme swatches are in the top bar).
- `../../launcher/AgentOrchestrator/web/`: the live phone web app, built from the user's original `web-app-concept`.
- `../superpowers/specs/2026-11-25-mobile-web-app-design.md`: says the web app was "built so it could one day replace the desktop's", and records that the user then chose a separate web app over one web UI for both.

## Direction under discussion

A WPF frame (sidebar, title bar, tray, dialogs) would host web pages for the occasional tabs: Text to Speech, Images, Model Hub, Skills, Learning, and Memory & Knowledge. Each page's web view is created when the tab opens and closed when it is left, so memory is only paid while one is open. The phone app could reuse those same pages. Not decided.

## Rule for building a tab from its concept (the user's, 2026-11-29)

A concept decides how a tab looks and is laid out. It doesn't decide what the tab contains. When a tab is built as a web
page, it keeps every feature, setting, option and rule the app has today, including anything the concept leaves out or
shows only as a sample. If the concept and the app disagree on content, the app wins; if they disagree on look, the
concept wins. A setting is only dropped when the user says so.
