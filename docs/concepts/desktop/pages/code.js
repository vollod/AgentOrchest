(() => {
const css = `
.pg-code .proj { font-weight:600; color:var(--text); }
.pg-code .path { display:inline-flex; gap:6px; align-items:center; color:var(--muted); font:12px "JetBrains Mono", Consolas, monospace; }
.pg-code .seg { grid-template-columns:auto auto; } .pg-code .seg button { padding:3px 10px; font-size:12px; }
.pg-code .tasks { margin:4px 0 18px; overflow:hidden; }
.pg-code .task { display:flex; align-items:center; gap:10px; padding:8px 14px; border-top:1px solid var(--line); font-size:13.5px; }
.pg-code .task:first-child { border-top:0; }
.pg-code .task .st { width:16px; height:16px; border-radius:50%; border:1.5px solid var(--muted); display:grid; place-items:center; flex:none; }
.pg-code .task.done .st { border-color:var(--add); color:var(--add); } .pg-code .task.done .st svg.i { width:10px; height:10px; stroke-width:2.4; }
.pg-code .task.now .st { border-color:var(--accent); background:radial-gradient(circle, var(--accent) 3px, transparent 3.5px); }
.pg-code .task.done .tx { color:var(--muted); }
.pg-code .task small { margin-left:auto; color:var(--muted); font-size:11.5px; white-space:nowrap; }
.pg-code .diff { margin:0 0 10px; overflow:hidden; }
.pg-code .diff summary { padding:8px 14px; }
.pg-code .diff .plus { color:var(--add); } .pg-code .diff .minus { color:var(--del); }
.pg-code .diff pre { margin:0; padding:6px 0; border-top:1px solid var(--line); font-size:12px; line-height:1.6; background:var(--deep); overflow-x:auto; }
.pg-code .diff pre span { display:block; padding:0 14px; white-space:pre; }
.pg-code .diff pre .a { background:color-mix(in srgb, var(--add) 14%, transparent); }
.pg-code .diff pre .d { background:color-mix(in srgb, var(--del) 14%, transparent); }
.pg-code .diff pre .c { color:var(--muted); }
.pg-code .deleg { border-left:2px solid var(--accent); background:color-mix(in srgb, var(--text) 3%, transparent); border-radius:0 10px 10px 0; padding:12px 14px; margin:16px 0 22px; }
.pg-code .flow { display:flex; align-items:center; gap:8px; flex-wrap:wrap; margin:8px 0; }
.pg-code .node { background:var(--field); border:1px solid var(--line); border-radius:9px; padding:6px 11px; font-size:12.5px; }
.pg-code .node b { display:block; font-weight:600; } .pg-code .node small { color:var(--muted); font-size:11px; }
.pg-code .node.live { border-color:var(--accent); }
.pg-code .flow > svg.i { color:var(--muted); }
.pg-code .deleg p { margin:0; color:var(--muted); font-size:12.5px; }
.pg-code .runhead { display:flex; align-items:center; gap:12px; margin:0 0 6px; flex-wrap:wrap; }
.pg-code .runhead h2 { font:500 23px/1.25 Newsreader, Georgia, serif; margin:0; }
.pg-code .prog { height:4px; background:var(--line); border-radius:2px; margin:6px 0 18px; overflow:hidden; } .pg-code .prog i { display:block; height:100%; width:50%; background:var(--accent); }
.pg-code .worker { padding:12px 0; border-top:1px solid var(--line); }
.pg-code .worker:first-of-type { border-top:0; }
`;
const diff = (file, stat, lines) => `<details class="card diff fold"${file === "weather.js" ? " open" : ""}><summary>${icon("edit")}<span class="fn">${file}</span>${stat}</summary><pre>${
  lines.map(l => `<span class="${{ "+": "a", "-": "d" }[l[0]] || "c"}">${l.replace(/</g, "&lt;")}</span>`).join("")}</pre></details>`;
const fold = (tag, text) => `<details class="fold"><summary><span class="ftag">${tag}</span><span class="ft">${text}</span></summary><div class="fb">${text}</div></details>`;
const tool = (name, args) => `<details class="fold"><summary><span class="ftag">TOOL</span><span class="fn">${name}</span><code class="ft">${args}</code><span class="ok">${icon("check")}</span></summary><div class="fb mono">ok</div></details>`;
const tasks = [["done", "Page skeleton: index.html and styles", "Reviewed · PASS"], ["done", "Forecast fetch in weather.js, cached ten minutes", "Reviewed · PASS"],
  ["now", "Today card under the header", "Implementer working"], ["", "7-day chart on a canvas under #today", "To do"]];

const html = `
<div class="convhead">
  <span class="mode">CODE</span>
  <label class="tg"><input type="checkbox" class="sw" checked> View thinking</label>
  <span class="proj">weather-app</span><button class="cc">Project ▾</button>
  <span class="path">${icon("folder")}C:\\Projects\\weather-app</span>
  <div class="seg" id="view"><button class="on" data-v="conv">Conversation</button><button data-v="run">Project run</button></div>
  <button class="primary sm" id="start">Start project</button>
  <div class="ctxcard" style="margin-left:0">Lead Context <small>▸</small><span class="ring" style="--p:41"></span></div>
</div>
<div class="thread"><div class="col">
 <div id="v-conv">
  <div class="umsg"><div class="bubble">Add a 7-day forecast chart to the weather dashboard, under today's card.</div><div class="stamp">11 minutes ago ${icon("copy")}</div></div>
  <div class="who">Lead</div>
  <div class="md">
    <p>I'll add <code>chart.js</code> beside <code>weather.js</code> and draw the daily highs and lows as two lines. The plan has four items:</p>
  </div>
  <div class="card tasks">${tasks.map(([s, t, n]) => `<div class="task ${s}"><span class="st">${s === "done" ? icon("check") : ""}</span><span class="tx">${t}</span><small>${n}</small></div>`).join("")}</div>
  ${diff("weather.js", '<span class="plus">+12</span><span class="minus">−3</span>', [
    "@@ export async function forecast(lat, lon) @@",
    "-  const url = `${BASE}?latitude=${lat}&longitude=${lon}&hourly=temperature_2m`;",
    "+  const url = `${BASE}?latitude=${lat}&longitude=${lon}`",
    "+    + \"&daily=temperature_2m_max,temperature_2m_min&forecast_days=7\";",
    "   const cached = cache.get(url);",
    "+  if (cached && Date.now() - cached.at < TEN_MINUTES) return cached.data;"])}
  ${diff("chart.js", '<span class="plus">+48</span><small style="color:var(--muted)">new file</small>', [
    "+export function drawChart(canvas, days) {", "+  const ctx = canvas.getContext(\"2d\");", "+  …"])}
  ${diff("index.html", '<span class="plus">+1</span>', ['   <section id="today"></section>', '+  <canvas id="week" height="160"></canvas>'])}
  <div class="deleg">
    <div class="who caps">Delegation · item 3 of 4</div>
    <div class="flow">
      <div class="node"><b>Lead</b><small>Qwen3.5-4B · plans</small></div>${icon("arrow")}
      <div class="node live"><b>Implementer</b><small>Qwen3.5-4B · writing</small></div>${icon("arrow")}
      <div class="node"><b>Reviewer</b><small>Qwen3.5-4B Q4_K_M · waiting</small></div>
    </div>
    <p>The Lead handed the today card to the Implementer; the Reviewer checks it when it's done.</p>
  </div>
  <div class="md"><p>The fetch test passes (4 of 4). Open <code>index.html</code> to see the chart.</p></div>
  <div class="meta">11 minutes ago ${icon("copy")} ${icon("speaker")} <span>38 tok/s</span></div>
 </div>
 <div id="v-run" hidden>
  <div class="runhead"><h2>Project run</h2><span class="tag" style="margin:0">ITEM 3 OF 4</span><span class="spacer"></span><button class="chip" id="stop">Stop</button></div>
  <div class="prog"><i></i></div>
  <div class="worker"><div class="who caps">Lead · <b>Qwen3.5-4B</b></div>
    ${fold("RESPONSE", "Item 2 of 4: the forecast fetch. The page skeleton is in place, so I'll add `weather.js` and call it from `index.html`.")}
    ${tool("write_file", '{"path":"weather.js"}')}${tool("run_checks", "{}")}
    ${fold("RESPONSE", "weather.js fetches the forecast, caches it for ten minutes and the fetch test passes. Item 2 is ready for review.")}</div>
  <div class="worker"><div class="who caps">Reviewer · <b>Qwen3.5-4B Q4_K_M</b></div>
    ${fold("RESPONSE", "PASS. The fetch is cached, errors fall back to the last forecast, and nothing outside weather.js changed.")}</div>
  <div class="worker"><div class="who caps">Lead · <b>Qwen3.5-4B</b></div>
    ${fold("RESPONSE", "Item 2 is recorded in STATE.md. Item 3 of 4: the today card.")}</div>
 </div>
</div></div>
<div class="composer"><div class="cbox">
  <div class="in"><button class="iconbtn" title="Attach">${icon("plus")}</button>
    <textarea placeholder="Enter to send, Shift+Enter for a new line"></textarea>
    <button class="iconbtn" title="Dictate">${icon("mic")}</button></div>
  <div class="cchips" id="chips">
    <span class="cc">${icon("lock")}<select><option>Allow Safe</option><option>Always Ask</option><option>Allow All</option></select></span>
    <button class="cc">${icon("eye")} Vision</button><button class="cc">${icon("globe")} Search</button>
    <button class="cc">${icon("braces")} Tools</button><button class="cc">${icon("image")} Image Gen ▾</button><button class="cc on">${icon("check")} Reviewer</button>
    <span class="spacer"></span>
    <span class="cc">Effort: <select><option>Default</option><option>Low</option><option>High</option></select></span>
    <span class="cc"><select><option>Lead</option><option>Implementer</option><option>Reviewer</option></select></span>
  </div>
</div></div>`;

registerPage({ id: "code", title: "Add the 7-day forecast chart ▾", nav: null, css,
  render(root, ctx) {
    root.classList.add("conv"); root.innerHTML = html;
    const $ = id => root.querySelector("#" + id);
    const view = v => { $("view").querySelectorAll("button").forEach(b => b.classList.toggle("on", b.dataset.v === v)); $("v-conv").hidden = v !== "conv"; $("v-run").hidden = v !== "run"; };
    $("view").onclick = e => { const b = e.target.closest("button"); if (b) view(b.dataset.v); };
    $("start").onclick = () => { view("run"); ctx.toast("Project started in C:\\Projects\\weather-app"); };
    $("stop").onclick = () => { view("conv"); ctx.toast("Project stopped after the current item."); };
    $("chips").onclick = e => { const b = e.target.closest("button.cc"); if (b) b.classList.toggle("on"); };
  } });
})();
