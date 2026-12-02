(() => {
const css = `
.pg-skills .wrap { display:grid; grid-template-columns:minmax(320px,1fr) minmax(320px,1fr); gap:20px; align-items:start; max-width:1240px; margin:0 auto; }
.pg-skills .intro { max-width:1240px; margin:0 auto; }
.pg-skills .tools { display:flex; gap:10px; align-items:center; flex-wrap:wrap; margin:0 0 14px; }
.pg-skills .tools .inp { flex:1; min-width:200px; }
.pg-skills .seg.src { grid-template-columns:repeat(4,auto); }
.pg-skills .seg.src button { padding:5px 12px; }
.pg-skills .srow2 { display:flex; gap:12px; padding:10px 14px; border-top:1px solid var(--line); cursor:pointer; align-items:center; }
.pg-skills .srow2:first-child { border-top:0; }
.pg-skills .srow2:hover { background:color-mix(in srgb, var(--raised) 50%, transparent); }
.pg-skills .srow2.on { background:var(--raised); box-shadow:inset 2px 0 0 var(--accent); }
.pg-skills .srow2 .body { flex:1; min-width:0; }
.pg-skills .srow2 .t { font-weight:600; font-size:13.5px; display:flex; gap:8px; align-items:center; }
.pg-skills .srow2 .d { color:var(--muted); font-size:12px; margin-top:2px; display:-webkit-box; -webkit-line-clamp:2; -webkit-box-orient:vertical; overflow:hidden; }
.pg-skills .tag.s { margin:0; font-size:9.5px; padding:1px 5px; }
.pg-skills .list { max-height:calc(100vh - 290px); overflow:auto; margin-bottom:0; }
.pg-skills .detail { position:sticky; top:0; overflow:hidden; }
.pg-skills .dh { padding:14px 16px; border-bottom:1px solid var(--line); display:flex; gap:12px; align-items:center; }
.pg-skills .dh h2 { margin:0; font:500 21px/1.2 Newsreader, Georgia, serif; }
.pg-skills .dh .note { margin-top:2px; }
.pg-skills .md { padding:14px 16px 16px; font:12.5px/1.65 "JetBrains Mono", Consolas, monospace; white-space:pre-wrap; max-height:calc(100vh - 340px); overflow:auto; color:var(--text); }
.pg-skills .md .fm { color:var(--c-c); } .pg-skills .md .h { color:var(--c-k); font-weight:600; }
.pg-skills .empty { padding:16px; color:var(--muted); font-size:12.5px; }
@media (max-width:980px) { .pg-skills .wrap { grid-template-columns:1fr; } .pg-skills .list, .pg-skills .md { max-height:none; } }
`;
const html = `
  <div class="intro">
    <h1>Skills</h1>
    <p class="sub">Skills switched on here are offered to the model in every Chat and Code conversation, and it loads one when the task calls for it. Any skill, on or off, can also be called in a message with /name.</p>
    <div class="tools"><button class="chip" id="new">New skill…</button><button class="chip" id="folder">Open skills folder</button>
      <span class="spacer"></span><span class="note" id="count"></span></div>
  </div>
  <div class="wrap">
    <div>
      <div class="tools"><span class="inp"><input id="q" placeholder="Search skills…"></span>
        <div class="seg src" id="src"><button class="on" data-s="">All</button><button data-s="app">App</button><button data-s="user">User</button><button data-s="plugin">Plugin</button></div></div>
      <div class="card list" id="list"></div>
    </div>
    <div class="card detail" id="detail"></div>
  </div>`;
// [name, description, source, on]
const S = [
  ["release-notes", "Write release notes from the commits since the last tag.", "user", false],
  ["weather-check", "Check the dashboard's forecast against Open-Meteo's for one city.", "user", false],
  ["blender", "Use when the user calls blender, /blender or $blender, or asks to model, render, convert or batch-process 3D files (.blend, .glb/.gltf, .fbx, .obj) with Blender, or to change the scene open in the user's Blender.", "app", true],
  ["commit", "Use when the user calls commit, /commit, or $commit to draft a commit message from the current changes and commit only after the user confirms.", "app", true],
  ["debug", "Use when the user calls debug, /debug, or $debug to find the cause of a bug and make the smallest safe fix, with a failing test first.", "app", true],
  ["explain", "Use when the user calls explain, /explain, or $explain to give a read-only tour of a file, feature or project.", "app", true],
  ["ffmpeg", "Use when the user calls ffmpeg, /ffmpeg or $ffmpeg, or asks to cut, convert, compress, resize or inspect video or audio, make a GIF, or pull frames out of a video.", "app", true],
  ["handoff", "Use when the user calls handoff, /handoff, or $handoff to write HANDOFF.md so a new chat or agent can continue the work.", "app", true],
  ["office-docs", "Use when the user calls office-docs, or asks for a Word document, PDF, Excel spreadsheet or slide deck as a file, or to convert between office formats.", "app", true],
  ["plan", "Use when the user calls plan, /plan, or $plan to write a short implementation plan with a check per step, then wait for approval.", "app", true],
  ["research", "Use when the user calls research, /research, or $research to research a technical question with the in-app browser and answer with cited sources.", "app", true],
  ["review", "Use when the user calls review, /review, or $review to review the current diff for bugs, without changing files.", "app", true],
  ["docx", "Create, read and edit Word documents (.docx), including tracked changes and comments.", "plugin", false],
  ["pdf", "Read, merge, split and fill PDF files, and extract their text and tables.", "plugin", true],
];
const SRC = { app: "APP", user: "USER", plugin: "PLUGIN" };
registerPage({ id: "skills", title: "Skills", nav: "Skills", css, status: "Skills · 11 on · folder C:\\Users\\Sam\\Skills",
render(root, ctx) {
  root.innerHTML = html;
  const $ = id => root.querySelector("#" + id), toast = ctx.toast;
  const esc = s => s.replace(/[&<>"]/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c]));
  let src = "", sel = "weather-check";
  const md = s => `<span class="fm">---
name: ${s[0]}
description: ${esc(s[1])}
---</span>

<span class="h"># /${s[0]}</span>

<span class="h">## When to use</span>
${esc(s[1])}

<span class="h">## Steps</span>
1. Read what the user asked and the files it names.
2. ${s[2] === "user" ? "Follow the steps Sam wrote for this skill." : "Follow the skill's checklist, one step at a time."}
3. Show the result and ask before anything that changes files.

<span class="h">## Rules</span>
- Keep it short: one result, one next step.
- Never run a command the user did not expect.`;
  function draw() {
    const q = $("q").value.toLowerCase(), rows = S.filter(s => (!src || s[2] === src) && (!q || (s[0] + " " + s[1]).toLowerCase().includes(q)));
    $("count").textContent = `${S.filter(s => s[3]).length} of ${S.length} switched on`;
    $("list").innerHTML = rows.length ? rows.map(s => `<div class="srow2 ${s[0] === sel ? "on" : ""}" data-n="${s[0]}"><div class="body"><div class="t">/${s[0]}<span class="tag s">${SRC[s[2]]}</span></div>
      <div class="d">${esc(s[1] || "No description.")}</div></div><input type="checkbox" class="sw" ${s[3] ? "checked" : ""} data-sw="${s[0]}" title="Offer this skill in every conversation"></div>`).join("")
      : `<div class="empty">No skill matches.</div>`;
    $("list").querySelectorAll(".srow2").forEach(r => r.onclick = e => {
      if (e.target.dataset.sw) { const s = S.find(x => x[0] === e.target.dataset.sw); s[3] = e.target.checked; toast(`/${s[0]} ${s[3] ? "is offered in every conversation" : "is off; /" + s[0] + " still works in a message"}`); $("count").textContent = `${S.filter(x => x[3]).length} of ${S.length} switched on`; if (sel === s[0]) detail(); return; }
      sel = r.dataset.n; draw(); detail(); });
  }
  function detail() {
    const s = S.find(x => x[0] === sel); if (!s) { $("detail").innerHTML = `<div class="empty">Pick a skill to read its SKILL.md.</div>`; return; }
    const path = s[2] === "app" ? `app\\skills\\${s[0]}\\SKILL.md` : s[2] === "user" ? `C:\\Users\\Sam\\Skills\\${s[0]}\\SKILL.md` : `plugins\\${s[0]}\\skills\\${s[0]}\\SKILL.md`;
    $("detail").innerHTML = `<div class="dh"><div style="flex:1;min-width:0"><h2>/${s[0]}</h2><div class="note">${SRC[s[2]]} · ${esc(path)}</div></div>
      ${s[2] === "user" ? `<button class="chip" id="edit">Edit</button>` : ""}<input type="checkbox" class="sw" id="dsw" ${s[3] ? "checked" : ""} title="Offer this skill in every conversation"></div>
      <div class="md">${md(s)}</div>`;
    $("dsw").onchange = e => { s[3] = e.target.checked; draw(); $("count").textContent = `${S.filter(x => x[3]).length} of ${S.length} switched on`; toast(`/${s[0]} ${s[3] ? "on" : "off"}`); };
    if ($("edit")) $("edit").onclick = () => toast("Opens SKILL.md in your editor.");
  }
  $("q").oninput = draw;
  $("src").onclick = e => { const b = e.target.closest("button"); if (!b) return; src = b.dataset.s; $("src").querySelectorAll("button").forEach(x => x.classList.toggle("on", x === b)); draw(); };
  $("new").onclick = () => toast("New skill: name it, describe when to use it, and it gets a SKILL.md.");
  $("folder").onclick = () => toast("Opens the skills folder in Explorer.");
  draw(); detail();
} });
})();
