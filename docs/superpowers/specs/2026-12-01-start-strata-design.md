# Start Strata button — design

Approved by the user 2026-12-01 ("Approve, build it").

## Intent

The user runs Strata (a separate local inference server for Qwen 3.8 Flash Next, a 40 GB MoE model, on the primary PC's
16 GB RTX 5080). They want one button in Agent Orchestrator that starts Strata **on the primary PC**, from the primary or
from any PC connected to it, and uses it through the existing **Flash Next Fast** worker. Strata and AO's own models share
one graphics card, so only one of them may hold it at a time.

## Behaviour

1. **Button** in the sidebar, directly above the call button row (above `CallPanel`, so a call's visualizer still grows
   between them). States: "Start Strata" → "Starting Strata… m:ss" (polling) → "Strata running"; clicking while running
   stops Strata (button returns to "Start Strata"). A failure shows a toast with Strata's message.
2. **Always on the primary PC.** On the primary (no `ShareHost`): free the other chat models here (local llama-server, the
   shared router's loaded models, the image server unless a picture is being made, speech GPU models as Unload all does),
   then start Strata. On a connected PC (`ShareHost` set): ask the primary over the share connection to do exactly that; the
   button shows the primary's Strata state (poll while starting and while the sidebar is visible).
3. **Remote access through the share.** The primary's share server (ImagePort 8782, Tailscale-bound, share-key checked)
   forwards `/strata/v1/...` to Strata's API (`http://127.0.0.1:8080/v1/...` — take the port from Strata's status
   `api_url`), replacing the client's Authorization with Strata's own key (`STRATA_API_KEY` from AO's saved keys). The
   remote PC never needs Strata's key.
4. **Remote worker.** On a connected PC, the first press also creates or updates that PC's custom worker titled
   "Flash Next Fast" to base_url `http://<primary>:8782/strata/v1`, model = Strata's served model id, key variable
   `AO_SHARE_KEY`. If no such worker exists it is created (kind specialist; copying the primary's system prompt is not
   required). The user still picks the worker themselves.
5. **Strata makes way.** On the primary, before any other chat model loads, Strata is stopped: a Chat/Code turn or project
   run whose worker is a local model (not a remote API worker; Flash Next Fast itself is remote and must NOT stop Strata),
   Load models, a request through the share for a shared llama-server model (POST `/v1/chat/completions` or
   `/v1/completions`, not GETs like `/v1/models`), and an image generation (local or for another PC). Pressing the button
   again brings Strata back.
6. **Unload all models** stops Strata: on the primary directly; on a connected PC through the existing `/share/unload`,
   which the primary extends to stop Strata too.

## Strata control

- Command: `strata.cmd` from PATH, else `W:\Strata\terminal\current\bin\strata.cmd` (setting `StrataCommand`, empty =
  detect). Profile: setting `StrataProfile`, empty = the only/first name from `strata profile list`
  (today `launch-iq3_xxs-128k`).
- Start: `strata runtime start --profile P --json` (no `--die-with-pid`: Strata keeps serving while AO restarts).
- Status: `strata runtime status --profile P --output json` → `state`, `generation_ready`, `api_url`.
  Ready = `generation_ready: true`. Poll every 2 s while starting; give up after 20 minutes (a cold start took ~15 min).
- Stop: `strata runtime stop --profile P --json`.
- Commands run hidden (no console window), off the UI thread, one at a time.

## Constraints

- `orchestrator.py` untouched unless unavoidable (stdlib-only if touched).
- No secrets in logs, settings.json, toasts or tests; the Strata key stays in ApiKeys.
- The share keeps its existing checks (Tailscale-only bind, share key); `/strata/` gets the same key check as `/v1/`.
- Tests never start the real Strata: the command runner is stubbable.

## Left to the builder

Exact placement of the "make way" hooks, the share endpoint names for start/stop/status (e.g. `/share/strata` GET status,
POST `{"action":"start"|"stop"}`), button styling (match the sidebar), and the smoke test's shape.
