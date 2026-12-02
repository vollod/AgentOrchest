(() => {
const css = `
.pg-learning .banner { border:1px solid var(--line); background:var(--field); border-radius:10px; padding:8px 14px; font-size:12.5px; margin:0 0 6px; }
.pg-learning .banner.err { color:#e57373; border-color:#e57373; }
.pg-learning .one h2 { font:600 11.5px Inter, sans-serif; letter-spacing:.06em; text-transform:uppercase; color:var(--muted); margin:28px 0 10px; }
.pg-learning .trow { display:grid; grid-template-columns:150px 1fr 90px; gap:14px; align-items:center; min-height:38px; font-size:13px; }
.pg-learning .trow .inp { width:90px; } .pg-learning .trow .inp input { text-align:right; padding-right:4px; }
.pg-learning .trow b { font-weight:500; text-align:right; padding-right:10px; font-family:"JetBrains Mono", Consolas, monospace; }
.pg-learning .btns { display:flex; gap:10px; align-items:center; flex-wrap:wrap; }
.pg-learning .btns .state { color:var(--muted); font-size:13px; margin-left:4px; }
.pg-learning .btns .primary[disabled], .pg-learning .chip[disabled] { opacity:.45; cursor:default; }
.pg-learning .brow { display:flex; gap:12px; align-items:center; padding:10px 14px; border-top:1px solid var(--line); }
.pg-learning .brow:first-child { border-top:0; }
.pg-learning .brow .body { flex:1; min-width:0; } .pg-learning .brow .id { font:12.5px "JetBrains Mono", Consolas, monospace; }
.pg-learning .brow .d { color:var(--muted); font-size:11.5px; margin-top:2px; }
.pg-learning .live { font-size:12px; font-weight:600; color:var(--accent2); } [data-theme="Parchment"] .pg-learning .live { color:var(--accent); }
.pg-learning .night { padding:14px 16px; }
.pg-learning .night .fn { font:11px "JetBrains Mono", Consolas, monospace; color:var(--muted); margin-bottom:8px; }
.pg-learning .night .kv { display:grid; grid-template-columns:120px 1fr; gap:4px 12px; font-size:13px; }
.pg-learning .night .kv span:nth-child(odd) { color:var(--muted); }
.pg-learning .outcome { font-weight:600; } .pg-learning .outcome.kept { color:var(--add); } .pg-learning .outcome.drop { color:var(--del); }
.pg-learning .score { display:flex; align-items:center; gap:10px; }
.pg-learning .score .arrow { color:var(--muted); }
.pg-learning .note { margin-top:8px; }
.pg-learning .confirm { margin-top:10px; padding:12px 14px; }
`;
const html = `
  <div class="one">
    <h1>Learning</h1>
    <p class="sub">The local student works on tasks, then trains on what it got right while you are away.</p>
    <div class="banner" id="banner" hidden></div>

    <h2>Time</h2>
    <div class="card pad">
      <div class="trow"><span>Maximum time (hours)</span><span></span><span class="inp"><input id="max" inputmode="decimal" placeholder="Hours, from 1 to 168"></span></div>
      <div class="trow"><span>Working hours</span><input type="range" id="slide" min="0" step="1"><span class="inp"><input id="work" inputmode="decimal" placeholder="Hours from 0 to the maximum"></span></div>
      <div class="trow"><span>Training hours</span><span></span><b id="sleep"></b></div>
      <div class="err" id="terr"></div>
      <button class="primary" id="save">Save</button>
      <p class="note">The maximum applies to each run of Start. Daily scheduling comes in a later phase.</p>
    </div>

    <h2>Run</h2>
    <div class="card pad">
      <div class="btns"><button class="primary" id="start">Start</button><button class="chip" id="stop">Stop</button><span class="state" id="state"></span></div>
      <p class="note">Uses the GPU while running; chat may load other models. Output: C:\\Users\\Sam\\AppData\\Local\\AgentOrchestrator\\learning\\learn-run.log</p>
    </div>

    <h2>Builds</h2>
    <div class="btns" style="margin-bottom:10px"><button class="chip" id="base">Use base model</button><span class="note" id="liveline" style="margin:0"></span></div>
    <div class="card list" id="builds" style="margin-bottom:0"></div>

    <h2>Last night</h2>
    <div class="card night" id="night"></div>

    <h2>Training runtime</h2>
    <div class="card pad">
      <div style="font-size:12.5px" id="rt"></div>
      <button class="chip" id="install" style="margin-top:10px">Install training runtime</button>
      <div class="card pad confirm" id="confirm" hidden>
        <div style="font-weight:600;margin-bottom:4px">Install training runtime</div>
        <div class="note" style="max-width:560px">About 3.5 GB download: a Python 3.12 environment with PyTorch (CUDA 12.8), Unsloth, transformers and TRL, plus llama.cpp's LoRA converter. It goes into C:\\Users\\Sam\\AppData\\Local\\AgentOrchestrator\\learning\\trainer-env and takes a while.</div>
        <div class="btns" style="margin-top:10px;justify-content:flex-end"><button class="chip" id="ccancel">Cancel</button><button class="primary" id="cgo">Install</button></div>
      </div>
    </div>
  </div>`;
registerPage({ id: "learning", title: "Learning", nav: "Learning", css, status: "Learning · not running · build 20261129-020000-n3 live",
render(root, ctx) {
  root.innerHTML = html;
  const $ = id => root.querySelector("#" + id);
  const H = n => (+n.toFixed(2)).toString();
  const num = t => { t = String(t).trim(); return t !== "" && isFinite(+t) && /^[-+]?(\d+\.?\d*|\.\d+)$/.test(t) ? +t : NaN; };
  // The same rules as the app's time split: max 1 to 168, work 0 to max, training is the rest.
  const split = (m, w) => {
    const max = num(m), work = num(w);
    if (!(max >= 1 && max <= 168)) return { err: "Maximum time must be a number of hours from 1 to 168." };
    if (!(work >= 0 && work <= max)) return { err: `Working hours must be a number from 0 to the maximum (${H(max)}).`, max };
    return { ok: true, max, work, sleep: max - work };
  };
  let anchor = { max: 24, work: 20 }, quiet = false, running = false, installed = false, liveBuild = null, installing = false;
  let builds = [
    { id: "20261129-020000-n3", created: "2026-11-29 02:00", night: 3, hidden: 0.71, gate: "passed", ready: true },
    { id: "20261128-020000-n2", created: "2026-11-28 02:00", night: 2, hidden: 0.66, gate: "passed", ready: true },
    { id: "20261127-020000-n1", created: "2026-11-27 02:00", night: 1, hidden: 0.62, gate: "passed", ready: false },
  ];
  liveBuild = builds[0].id;
  const banner = (m, bad) => { $("banner").hidden = !m; $("banner").textContent = m || ""; $("banner").classList.toggle("err", !!bad); };

  function showTime() {
    const s = split($("max").value, $("work").value);
    $("terr").textContent = s.err || ""; $("sleep").textContent = s.ok ? H(s.sleep) : "—"; $("save").disabled = !s.ok;
    if (s.ok) { quiet = true; $("slide").max = s.max; $("slide").value = s.work; quiet = false; }
  }
  $("max").value = anchor.max; $("work").value = anchor.work; $("slide").max = 24; $("slide").value = 20;
  $("max").oninput = () => { if (quiet) return; const m = num($("max").value);
    if (m >= 1 && m <= 168) { quiet = true; // keep the split's proportion, to a tenth of an hour
      $("work").value = H(Math.min(m, Math.max(0, Math.round(anchor.work * m / anchor.max * 10) / 10))); quiet = false; }
    showTime(); };
  $("work").oninput = () => { if (quiet) return; showTime(); const s = split($("max").value, $("work").value); if (s.ok) anchor = { max: s.max, work: s.work }; };
  $("slide").oninput = () => { if (!quiet) { $("work").value = $("slide").value; showTime(); const s = split($("max").value, $("work").value); if (s.ok) anchor = { max: s.max, work: s.work }; } };
  $("save").onclick = () => { const s = split($("max").value, $("work").value); if (!s.ok) return; anchor = { max: s.max, work: s.work };
    banner(`Saved: ${H(s.work)} hours working, ${H(s.sleep)} training.`); };
  showTime();

  function drawRun() { $("start").disabled = running; $("stop").disabled = !running; $("state").textContent = running ? "Running." : "Not running.";
    ctxStatus(); }
  const ctxStatus = () => { const el = document.getElementById("sh-status"); if (el) el.textContent = `Learning · ${running ? "running" : "not running"} · ${liveBuild ? "build " + liveBuild + " live" : "base model live"}`; };
  $("start").onclick = () => { running = true; banner("Started."); drawRun(); };
  $("stop").onclick = () => { banner("Stop asked: the run ends at its next step."); running = false; setTimeout(() => { if ($("start").isConnected) banner("The run ended (exit code 0)."); }, 1200); drawRun(); };

  function drawBuilds() {
    $("liveline").textContent = liveBuild ? `Live: ${liveBuild}.` : "Live: the base model."; $("base").disabled = !liveBuild;
    $("builds").innerHTML = builds.length ? builds.map(b => `<div class="brow"><div class="body"><div class="id">${b.id}</div>
      <div class="d">${[b.created, "night " + b.night, "hidden score " + b.hidden, "gate " + b.gate, b.ready ? "" : "incomplete (no READY)"].filter(Boolean).join(" · ")}</div></div>
      ${b.id === liveBuild ? `<span class="live">Live</span>` : b.ready ? `<button class="chip" data-rb="${b.id}">Roll back to this</button>` : ""}</div>`).join("")
      : `<div class="brow"><div class="d">No builds yet. The first night that passes the exam makes one.</div></div>`;
    $("builds").querySelectorAll("[data-rb]").forEach(b => b.onclick = () => { liveBuild = b.dataset.rb; banner(`${liveBuild} is live.`); drawBuilds(); ctxStatus(); });
  }
  $("base").onclick = () => { liveBuild = null; banner("The base model is live."); drawBuilds(); ctxStatus(); };
  drawBuilds();

  $("night").innerHTML = `<div class="fn">night-20261129-020000.json</div><div class="kv">
    <span>Date</span><span>2026-11-29 02:00</span>
    <span>Outcome</span><span class="outcome kept">promoted (kept)</span>
    <span>Hidden score</span><span class="score">live 0.66 <span class="arrow">→</span> candidate 0.71</span>
    <span>Errors</span><span>none</span></div>
    <p class="note" style="margin-bottom:0">A candidate that does not beat the live model on the hidden exam is shown here as <span class="outcome drop">discarded</span> and never goes live.</p>`;

  function drawRt() { $("rt").textContent = installed ? "Installed: C:\\Users\\Sam\\AppData\\Local\\AgentOrchestrator\\learning\\trainer-env\\Scripts\\python.exe"
      : "Not installed. Training needs it: a night without it ends with an error.";
    $("install").textContent = installing ? "Installing…" : "Install training runtime"; $("install").disabled = installing; }
  $("install").onclick = () => { $("confirm").hidden = false; };
  $("ccancel").onclick = () => { $("confirm").hidden = true; };
  $("cgo").onclick = () => { $("confirm").hidden = true; installing = true; drawRt();
    setTimeout(() => { installing = false; installed = true; if ($("rt").isConnected) { drawRt(); banner("The training runtime is installed."); } }, 2000); };
  drawRt(); drawRun();
} });
})();
