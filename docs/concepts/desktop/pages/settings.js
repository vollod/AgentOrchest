(() => {
const css = `
.pg-settings .modal { width:min(960px, 100%); height:min(760px, 92vh); margin-top:2vh; display:grid; grid-template-columns:220px 1fr; overflow:hidden; position:relative; }
.pg-settings .nv { scrollbar-width:none; display:flex; flex-direction:column; gap:2px; padding:22px 14px 16px; border-right:1px solid var(--line); }
.pg-settings .nv .hd { font-size:10.5px; font-weight:600; letter-spacing:.08em; color:var(--muted); padding:0 10px 10px; }
.pg-settings .nv button { display:flex; align-items:center; gap:10px; padding:7px 10px; border:0; border-radius:7px; background:transparent; color:var(--text); cursor:pointer; text-align:left; }
.pg-settings .nv button:hover:not(.on) { background:color-mix(in srgb, var(--field) 60%, transparent); }
.pg-settings .nv button.on { background:var(--field); box-shadow:inset 2px 0 0 var(--accent); }
.pg-settings .nv .foot { margin-top:auto; color:var(--muted); font-size:11.5px; display:flex; flex-direction:column; gap:10px; padding:0 10px; }
.pg-settings .nv .foot label { display:flex; gap:8px; align-items:center; cursor:pointer; }
.pg-settings .body { overflow:auto; margin:46px 4px 10px 0; padding:0 28px 18px 32px; min-width:0; } /* scrollbar starts under the close button */
.pg-settings .x { background:var(--side); z-index:2; position:absolute; top:10px; right:10px; }
.pg-settings h1 { margin-bottom:14px; }
.pg-settings h2 { font:500 21px/1.2 Newsreader, Georgia, serif; margin:28px 0 8px; } .pg-settings h2:first-of-type { margin-top:6px; }
.pg-settings .row { padding:12px 0; border-top:1px solid var(--line); }
.pg-settings h2 + .row, .pg-settings h2 + .sub2 + .row { border-top:0; }
.pg-settings .row .rt { display:flex; align-items:center; justify-content:space-between; gap:16px; }
.pg-settings .row .nt { color:var(--muted); font-size:12.5px; margin-top:4px; max-width:640px; }
.pg-settings .hide-d .nt { display:none; }
.pg-settings .lbl2 { font-weight:500; }
.pg-settings .themes { display:grid; grid-template-columns:repeat(3, 1fr); gap:10px; margin:10px 0 14px; }
.pg-settings .tc { border:1px solid var(--line); border-radius:12px; padding:8px; cursor:pointer; background:var(--field); text-align:left; color:var(--text); }
.pg-settings .tc.on { border-color:var(--accent); box-shadow:0 0 0 1px var(--accent); }
.pg-settings .tc .pv { height:44px; border-radius:7px; display:grid; grid-template-columns:28% 1fr; overflow:hidden; border:1px solid rgba(128,128,128,.25); margin-bottom:7px; }
.pg-settings .tc .pv i { display:block; } .pg-settings .tc .pv b { display:block; position:relative; }
.pg-settings .tc .pv b::after { content:""; position:absolute; left:8px; top:10px; width:40%; height:5px; border-radius:3px; background:var(--a); }
.pg-settings .tc b.t { font-weight:600; } .pg-settings .tc small { display:block; color:var(--muted); font-size:11.5px; line-height:1.3; }
.pg-settings .acc { display:flex; gap:8px; flex-wrap:wrap; align-items:center; margin:6px 0 4px; }
.pg-settings .ac { display:inline-flex; gap:7px; align-items:center; padding:5px 11px 5px 7px; border:1px solid var(--line); border-radius:20px; background:transparent; cursor:pointer; color:var(--text); font-size:12.5px; }
.pg-settings .ac i { width:14px; height:14px; border-radius:50%; display:block; }
.pg-settings .ac.on { border-color:var(--text); }
.pg-settings .opt { display:flex; flex-direction:column; gap:2px; padding:7px 0; }
.pg-settings .opt .radio { flex:none; }
.pg-settings .opt .nt { margin:0 0 0 26px; }
.pg-settings .inline { display:flex; gap:20px; margin-top:6px; flex-wrap:wrap; }
.pg-settings .code { display:flex; flex-wrap:wrap; gap:10px; align-items:center; margin-top:8px; }
.pg-settings .code .inp { flex:1; } .pg-settings .code code { flex:1; font-size:12.5px; }
.pg-settings .appl { display:flex; flex-direction:column; gap:6px; margin-top:8px; }
.pg-settings .appl div { display:flex; justify-content:space-between; align-items:center; padding:6px 12px; background:var(--main); border:1px solid var(--line); border-radius:8px; }
.pg-settings .key { min-width:110px; text-align:center; font-family:"JetBrains Mono", Consolas, monospace; cursor:pointer; background:var(--main); border:1px solid var(--line); border-radius:8px; padding:6px 14px; }
.pg-settings .key.listen { border-color:var(--accent); color:var(--muted); }
.pg-settings .status { color:var(--muted); font-size:12.5px; }
@media (max-width:760px) {
  .pg-settings .modal { grid-template-columns:minmax(0,1fr); grid-template-rows:auto 1fr; height:92vh; margin-top:0; }
  .pg-settings .nv { flex-direction:row; overflow-x:auto; border-right:0; border-bottom:1px solid var(--line); padding:12px 40px 8px 10px; gap:4px; }
  .pg-settings .nv .hd, .pg-settings .nv .foot { display:none; }
  .pg-settings .nv button { white-space:nowrap; }
  .pg-settings .body { padding:18px 16px; }
  .pg-settings .themes { grid-template-columns:1fr 1fr; }
}`;

const TABS = [["General", "gear"], ["System", "monitor"], ["Appearance", "palette"], ["Models", "layers", "Models & Agents"],
  ["Connections", "link"], ["Controls", "keyboard"], ["Plugins", "puzzle"]];
const THEMES = [["Graphite", "Graphite", "Flat dark gray with light gray accents (default)", "#262626", "#1e1e1e", "#C0C0C0"],
  ["ParchmentDark", "Dark Parchment", "Warm dark gray with clay accents", "#2a2421", "#241e1c", "#D97757"],
  ["Parchment", "Parchment", "Light warm paper with clay accents", "#ebe5dc", "#f4f3ee", "#C15F3C"],
  ["Oled", "OLED", "Pure black, flat, purple accents", "#0f0c13", "#000", "#9B6BFF"],
  ["Gold", "Gold", "The original dark gold theme", "#1c1913", "#12100b", "#D4A017"],
  ["Glass", "Glass", "Translucent blue modern theme", "#1a2436", "#13192a", "#6EA8FF"]];
const ACCENTS = [["Silver", "#C0C0C0", "#DCDCDC", "#141414"], ["Clay", "#C15F3C", "#D97757", "#FFFFFF"], ["Purple", "#9B6BFF", "#C0A3FF", "#FFFFFF"],
  ["Light blue", "#6EA8FF", "#BDD7FF", "#101522"], ["Gold", "#D4A017", "#F0C040", "#0A0A0C"], ["Blue", "#3B82F6", "#7FB0FF", "#FFFFFF"]];

// Row kinds: [kind, label, hint, ...]  t toggle(on), s select(options, value), r radios(options [label, hint]), b button(text), k note-only
const SECTIONS = {
General: [
  ["Startup", [["t", "Start with Windows", "Opens in the system tray when you sign in to Windows, so its models, sharing and the phone app are ready. Closing the window keeps the app running in the tray: click its icon to open it again, or right-click it to quit.", 1]]],
  ["Notifications", [["t", "Notify when done", "A desktop notification when a reply or project run finishes, only while Agent Orchestrator is not the window in front. Click it to come back.", 1]]],
  ["Links", [["s", "Open links in", "Where a link in a reply opens: the browser beside the conversation, or your own default browser.", ["Ask me", "In-app browser", "Default browser"], "In-app browser"],
    ["s", "Tabs the model may open", "The most browser tabs the model opens on its own when it follows its searches and pages; past that it reuses its oldest. You can always open more yourself.", ["2", "4", "6", "8", "12"], "6"]]],
  ["Computer use", [["t", "Let the model use applications", "In Chat and Code, the model may use one window of an approved application per reply with your real mouse and keyboard: it clicks, types and presses keys as you would, so leave the computer alone while it works. Press Esc at any time to stop it. Admin windows cannot be used.", 0],
    ["apps", "Approved applications"]]],
  ["Usage stats", [["b", "Usage stats", "Your profile's lifetime tokens, peak day, longest task and streaks. They are kept when chats are deleted, until you reset them here.", "Reset usage stats"]]]],
System: [
  ["Model runtime", [["b", "llama-server", "Local models run on llama.cpp's llama-server, which the app starts and stops itself.", "Download llama-server", "llama-server not installed"],
    ["folders"]]],
  ["Code engine", [["r", "Code engine", "", [["Built-in", ""], ["Pi (pi.dev agent harness)", "Pi runs the Code lead's agent loop on the same model, with its own edit tool, sessions and compaction; the folder grants, your workers, skills and Start project stay the same."]], 0],
    ["b", "Pi", "", "Install Pi", "Pi not installed"]]],
  ["Command sandbox", [["t", "Full access: commands run outside the sandbox", "Off the sandbox: commands run as you, with your rights, anywhere on this PC and with the network, and the model's file tools read and write files on every drive except Windows\\System32, in Code and in normal chats. api_key.txt, .git folders and Agent Orchestrator's own folder stay off limits, and folders you added as read-only stay read-only.", 0],
    ["t", "Commands may use the network without asking", "", 0],
    ["b", "Sandbox access", "Model commands run in a Windows AppContainer: they can write only the project and the folders you grant it, cannot read the rest of your files, and have no network unless allowed. Asking for more shows you a dialog.", "Set up sandbox access…"]]]],
Appearance: [
  ["Theme", [["themes"], ["accent"]]],
  ["Conversation", [["t", "Center the conversation", "On: messages and the message box keep a readable width in the middle of the column. Off: they fill the column.", 1],
    ["s", "Reading size", "How replies and your messages read: Comfortable and Large give the text more room, as ChatGPT does. Compact is the denser layout.", ["Compact", "Comfortable", "Large"], "Comfortable"],
    ["s", "Emoji in replies", "How many emoji the models use when they answer you, in Chat and Code. Summaries, reviews and code never get them.", ["None", "Less", "Standard", "More"], "Standard"],
    ["t", "Show the context percentage", "The Context card shows how full the context is as a number (e.g. 34%) beside its ring.", 0],
    ["t", "Suggest a next message", "After a Chat reply the model suggests what you might send next: it shows gray in the empty message box, and Tab fills it in. Needs Keep models loaded.", 1]]]],
Models: [
  ["Loading", [["t", "Keep models loaded", "On: models stay loaded between chat messages, so replies start faster (they are unloaded when the app closes). Off: each reply unloads the models it loaded, freeing GPU memory.", 1],
    ["r", "Several models at once", "", [["Never", "One model at a time: loading another unloads the previous one."],
      ["If they fit the GPU", "Models stay loaded side by side while they fit in free GPU memory; otherwise the oldest loaded model is unloaded first. Needs an NVIDIA GPU (without one it behaves like Never)."],
      ["Load anyway", "Every model stays loaded whatever the memory; what doesn't fit spills into system RAM and runs slower."]], 1]]],
  ["Workflow", [["r", "Workflow", "", [["Lead + Reviewer", "The lead does the work and the reviewer checks every finished item."],
    ["Lead + Implementer + Reviewer", "The lead plans, the implementer writes every change, and the reviewer checks each item."],
    ["Lead only", "The lead does everything alone: no implementer, no reviewer. Fastest; best with a strong model."]], 1]]]],
Connections: [
  ["Phone app", [["t", "Phone app over Tailscale", "Only your own devices signed in to your Tailscale account can open it; no password needed.", 1],
    ["code", "http://100.101.102.103:7878"]]],
  ["Share models with my other PCs", [["t", "Run this PC's models for the app on your other PCs, over Tailscale", "", 0],
    ["code", "ao-share:eyJ1Ijoi…sk-…a91f", "Copy", "New key"],
    ["k", "", "Paste the connection code on your other PC, below. It holds the key: anyone with it can use these models. New key signs the other PCs out."],
    ["input", "Connect to another PC", "Paste a connection code", "Connect", "Disconnect"],
    ["b", "Presets", "Connected, the Remote API page lists the primary PC's models under Primary PC, for any agent.", "Copy presets from the primary PC"]]],
  ["Local API for my apps", [["t", "Let apps on this PC use AO's workers and image models", "", 0],
    ["code", "http://127.0.0.1:7879/v1  ·  sk-…c3d2", "Copy", "New key"],
    ["k", "", "Base URL above, this key as the API key, and a worker name (planner, or a custom worker) as the model. New key signs your apps out."]]]],
Controls: [
  ["", [["key", "Push-to-talk key", "In a call set to push to talk (the button left of the call button), the microphone is heard only while this key is held, even with Agent Orchestrator in the background. Click the box, then press a key, with Ctrl, Alt or Shift if you like; Esc cancels."]]]],
Plugins: [
  ["Ponytail", [["r", "Ponytail", "Adds the Ponytail prompt after every model's system prompt, in all chats: the smallest change that fully works, no code nobody asked for. Lite names the smaller option, Ultra also pushes back on the request. Also /ponytail off, lite, full or ultra. About 1,000 tokens a message.", [["Off", ""], ["Lite", ""], ["Full", ""], ["Ultra", ""]], 2, "inline"]]]]
};

registerPage({ id: "settings", title: "Settings", nav: null, overlay: true, css,
render(root, ctx) {
  const esc = s => String(s).replace(/[&<>"]/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c]));
  let tab = "General", theme = document.body.dataset.theme || "Graphite", accent = null, grp = 0;
  root.innerHTML = `<div class="modal"><nav class="nv"><div class="hd">SETTINGS</div>${TABS.map(t => `<button data-tab="${t[0]}">${icon(t[1])}${esc(t[2] || t[0])}</button>`).join("")}
    <div class="foot"><label><input type="checkbox" class="sw" id="hd"> Hide descriptions</label><span>Version 1.1.0 (5c06bc3)</span></div></nav>
    <div class="body" id="body"></div><button class="iconbtn x" title="Close">${icon("close")}</button></div>`;
  const $ = id => root.querySelector("#" + id), body = $("body");

  function rowHtml(r) {
    const k = r[0], n = h => h ? `<div class="nt">${esc(h)}</div>` : "";
    if (k === "t") return `<div class="row"><div class="rt"><span class="lbl2">${esc(r[1])}</span><input type="checkbox" class="sw"${r[3] ? " checked" : ""}></div>${n(r[2])}</div>`;
    if (k === "s") return `<div class="row"><div class="rt"><span class="lbl2">${esc(r[1])}</span><span class="inp w120"><select>${r[3].map(o => `<option${o === r[4] ? " selected" : ""}>${esc(o)}</option>`).join("")}</select></span></div>${n(r[2])}</div>`;
    if (k === "r") { const g = "g" + grp++; return `<div class="row"><div class="lbl2">${esc(r[1])}</div>${n(r[2])}<div class="${r[5] ? "inline" : ""}">${r[3].map((o, i) =>
      `<div class="opt"><label class="radio"><input type="radio" name="${g}"${i === r[4] ? " checked" : ""}>${esc(o[0])}</label>${n(o[1])}</div>`).join("")}</div></div>`; }
    if (k === "b") return `<div class="row"><div class="rt"><span class="lbl2">${esc(r[1])}</span><span style="display:flex;gap:12px;align-items:center"><span class="status">${esc(r[4] || "")}</span><button class="chip" data-toast="${esc(r[3])}">${esc(r[3])}</button></span></div>${n(r[2])}</div>`;
    if (k === "apps") return `<div class="row"><div class="rt"><span class="lbl2">${esc(r[1])}</span><button class="chip" data-toast="Add application: pick one of the apps that are open.">Add application ▾</button></div>
      <div class="appl"><div>Notepad<a class="link" data-rm>Remove</a></div><div>Calculator<a class="link" data-rm>Remove</a></div></div></div>`;
    if (k === "folders") return `<div class="row"><div class="lbl2">Models folders</div><div class="appl"><div><code>C:\\Models</code><a class="link" data-rm>Remove</a></div><div><code>D:\\gguf</code><a class="link" data-rm>Remove</a></div></div>
      <div style="margin-top:8px"><button class="chip" data-toast="Add models folder…">Add models folder…</button></div>${n("GGUF files are found in the Hugging Face cache (where Hugging Face downloads go) and in these folders, with their subfolders.")}</div>`;
    if (k === "code") return `<div class="row"><div class="code"><code>${esc(r[1])}</code>${[r[2] || "Copy", r[3]].filter(Boolean).map(b => `<button class="chip" data-toast="${esc(b)}: done.">${esc(b)}</button>`).join("")}</div></div>`;
    if (k === "k") return `<div class="row" style="border:0;padding-top:0"><div class="nt">${esc(r[2])}</div></div>`;
    if (k === "input") return `<div class="row"><div class="lbl2">${esc(r[1])}</div><div class="code"><span class="inp"><input placeholder="${esc(r[2])}"></span><button class="chip" data-toast="Connected to the other PC.">${r[3]}</button><button class="chip" data-toast="Disconnected.">${r[4]}</button></div></div>`;
    if (k === "key") return `<div class="row"><div class="rt"><span class="lbl2">${esc(r[1])}</span><span style="display:flex;gap:8px;align-items:center"><button class="key" id="key">F8</button><button class="chip" id="kreset" title="Back to F8">Reset</button></span></div>${n(r[2])}</div>`;
    if (k === "themes") return `<div class="themes">${THEMES.map(t => `<button class="tc${t[0] === theme ? " on" : ""}" data-theme-pick="${t[0]}"><div class="pv" style="background:${t[4]};--a:${t[5]}"><i style="background:${t[3]}"></i><b></b></div><b class="t">${t[1]}</b><small>${t[2]}</small></button>`).join("")}</div>`;
    if (k === "accent") return `<div class="lbl2">Accent</div><div class="acc">${ACCENTS.map(a => `<button class="ac${accent === a[0] ? " on" : ""}" data-acc="${a[0]}"><i style="background:${a[1]}"></i>${a[0]}</button>`).join("")}</div><div class="nt">Each theme remembers its own accent colour.</div>`;
    return "";
  }
  function draw() {
    root.querySelectorAll("[data-tab]").forEach(b => b.classList.toggle("on", b.dataset.tab === tab));
    grp = 0;
    body.innerHTML = `<h1>${esc((TABS.find(t => t[0] === tab)[2]) || tab)}</h1>` + SECTIONS[tab].map(([h, rows]) => (h ? `<h2>${esc(h)}</h2>` : "") + rows.map(rowHtml).join("")).join("");
    body.scrollTop = 0;
    const key = $("key");
    if (key) {
      key.onclick = () => { key.textContent = "Press a key…"; key.classList.add("listen"); key.focus(); };
      key.onkeydown = e => { e.preventDefault(); if (!key.classList.contains("listen")) return; key.classList.remove("listen");
        key.textContent = e.key === "Escape" ? "F8" : [e.ctrlKey && "Ctrl", e.altKey && "Alt", e.shiftKey && "Shift", !/^(Control|Alt|Shift)$/.test(e.key) && (e.key.length === 1 ? e.key.toUpperCase() : e.key)].filter(Boolean).join("+") || "F8"; };
      $("kreset").onclick = () => key.textContent = "F8";
    }
  }
  root.onclick = e => {
    const t = e.target.closest("[data-tab],[data-theme-pick],[data-acc],[data-toast],[data-rm],.x");
    if (!t) return;
    if (t.classList.contains("x")) ctx.back();
    else if (t.dataset.tab) { tab = t.dataset.tab; draw(); }
    else if (t.dataset.themePick) { theme = t.dataset.themePick; accent = null; ctx.setTheme(theme); draw(); }
    else if (t.dataset.acc) { const a = ACCENTS.find(x => x[0] === t.dataset.acc), s = document.body.style; accent = a[0];
      s.setProperty("--accent", a[1]); s.setProperty("--accent2", a[2]); s.setProperty("--onaccent", a[3]); draw(); }
    else if (t.dataset.toast) ctx.toast(t.dataset.toast);
    else t.parentElement.remove();
  };
  $("hd").onchange = e => body.classList.toggle("hide-d", e.target.checked);
  draw();
} });
})();
