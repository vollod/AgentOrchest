(() => {
const css = `
.pg-images { padding:22px 24px 20px; }
.pg-images .head { display:flex; align-items:center; gap:16px; flex-wrap:wrap; margin-bottom:16px; }
.pg-images .head h1 { margin:0; }
.pg-images .head .seg { width:220px; margin-left:auto; }
.pg-images .head .tag { margin:0; }
.pg-images .wrap { display:grid; grid-template-columns:minmax(300px,380px) 1fr; gap:18px; align-items:start; }
.pg-images .form { padding:0; overflow:hidden; }
.pg-images .form .blk { padding:12px 16px; border-top:1px solid var(--line); }
.pg-images .form .blk:first-child { border-top:0; }
.pg-images .mi { display:flex; gap:10px; align-items:center; flex-wrap:wrap; font-size:12px; color:var(--muted); }
.pg-images .mi .chipnote { font:11px "JetBrains Mono", Consolas, monospace; background:var(--main); border:1px solid var(--line); border-radius:6px; padding:2px 8px; }
.pg-images .two { display:grid; grid-template-columns:1fr 1fr; gap:10px 14px; }
.pg-images .fl { font-size:11.5px; font-weight:600; letter-spacing:.05em; text-transform:uppercase; color:var(--muted); margin:0 0 6px; display:flex; justify-content:space-between; }
.pg-images textarea { width:100%; resize:vertical; background:var(--main); border:1px solid var(--line); border-radius:8px; padding:9px 11px; outline:0; font-size:13.5px; line-height:1.5; }
.pg-images textarea:focus { border-color:var(--accent); }
.pg-images .lock { color:var(--muted); cursor:pointer; background:none; border:0; padding:0 4px; }
.pg-images .lock.on { color:var(--accent2); }
.pg-images .dims { display:grid; grid-template-columns:1fr auto 1fr; gap:8px; align-items:center; }
.pg-images .adv > summary { cursor:pointer; font-size:11.5px; font-weight:600; letter-spacing:.05em; text-transform:uppercase; color:var(--muted); list-style:none; }
.pg-images .adv > summary::before { content:"▸ "; }
.pg-images .adv[open] > summary::before { content:"▾ "; }
.pg-images .start { display:flex; gap:12px; align-items:center; margin:12px 0 10px; }
.pg-images .start .thumb { width:56px; height:56px; border-radius:8px; flex:none; border:1px dashed var(--line); display:grid; place-items:center; color:var(--muted); font-size:11px; text-align:center; }
.pg-images .start .thumb.has { border-style:solid; }
.pg-images .gen { width:100%; justify-content:center; padding:10px; font-size:14px; }
.pg-images .stage { padding:14px; }
.pg-images .canvas { display:grid; place-items:center; height:min(56vh,540px); background:var(--deep); border-radius:10px; overflow:hidden; position:relative; }
.pg-images .pic { border-radius:4px; max-width:100%; max-height:100%; box-shadow:0 8px 30px rgba(0,0,0,.35); position:relative; overflow:hidden; }
.pg-images .pic .sun { position:absolute; width:20%; aspect-ratio:1; border-radius:50%; right:22%; top:28%; background:#ffd479; opacity:.9; }
.pg-images .pic .hill { position:absolute; left:-10%; right:-10%; bottom:-30%; height:62%; border-radius:50% 50% 0 0; background:rgba(30,16,50,.55); }
.pg-images .pic .hill.b { bottom:-42%; height:52%; left:-30%; right:10%; background:rgba(15,8,30,.6); }
.pg-images .zoom { position:absolute; right:12px; bottom:12px; display:flex; gap:2px; background:var(--raised); border:1px solid var(--line); border-radius:8px; padding:3px; }
.pg-images .zoom button { border:0; background:transparent; color:var(--muted); padding:3px 9px; border-radius:6px; cursor:pointer; font-size:12px; }
.pg-images .zoom button.on { background:var(--field); color:var(--text); }
.pg-images .live { position:absolute; left:12px; top:12px; font:11px "JetBrains Mono", Consolas, monospace; background:var(--raised); border:1px solid var(--line); border-radius:6px; padding:2px 8px; color:var(--muted); }
.pg-images .bar { height:4px; background:var(--line); border-radius:2px; overflow:hidden; }
.pg-images .bar i { display:block; height:100%; background:var(--accent); width:0; transition:width .3s; }
.pg-images .qrow { display:flex; align-items:center; gap:12px; padding:8px 16px; border-top:1px solid var(--line); font-size:13px; }
.pg-images .qrow:first-child { border-top:0; }
.pg-images .qrow .qi { flex:1; min-width:0; }
.pg-images .qrow .qi div:first-child { white-space:nowrap; overflow:hidden; text-overflow:ellipsis; }
.pg-images .qrow .st { font-size:11.5px; color:var(--muted); margin-bottom:4px; }
.pg-images .qrow a { color:var(--muted); cursor:pointer; font-size:12.5px; } .pg-images .qrow a:hover { color:var(--text); }
.pg-images .qrow .mini { width:34px; height:34px; border-radius:6px; flex:none; }
.pg-images .gal { padding:14px 16px; margin-top:16px; }
.pg-images .gh { display:flex; align-items:center; gap:12px; margin-bottom:10px; }
.pg-images .gh .lbl { margin:0; } .pg-images .gh .cnt { color:var(--muted); font-size:12px; }
.pg-images .grid { display:grid; grid-template-columns:repeat(auto-fill,minmax(104px,1fr)); gap:10px; }
.pg-images .g { aspect-ratio:1; border-radius:10px; cursor:pointer; border:2px solid transparent; position:relative; }
.pg-images .g.on { border-color:var(--text); }
.pg-images .g:hover .x { opacity:1; }
.pg-images .g .x { position:absolute; top:4px; right:4px; opacity:0; background:rgba(0,0,0,.6); color:#fff; border-radius:50%; width:20px; height:20px; display:grid; place-items:center; font-size:12px; }
.pg-images .empty { color:var(--muted); font-size:12.5px; padding:6px 0; }
@media (max-width:980px) { .pg-images .wrap { grid-template-columns:1fr; } .pg-images .head .seg { margin-left:0; } }
`;
const html = `
  <div class="head">
    <h1>Image Generation</h1>
    <div class="seg" id="conn"><button class="on" data-c="Local">Local</button><button data-c="Remote PC">Remote PC</button></div>
    <span class="tag" id="mtag">Z-Image Turbo</span>
  </div>
  <div class="wrap">
    <div>
      <div class="card form">
        <div class="blk mi"><b>MODEL INFO</b><span class="chipnote" id="minfo">3 image models on this PC</span>
          <a class="link" id="folder">Choose folder…</a><a class="link" id="orlink">Use OpenRouter…</a></div>
        <div class="blk two" style="grid-template-columns:1fr">
          <label class="f">Model<span class="inp"><select id="model">
            <optgroup label="On this PC"><option>Z-Image Turbo · Recommended · runs on 4-6 GB</option><option>Qwen-Image · 20 GB</option><option>FLUX.1 [schnell] · 12 GB</option></optgroup>
            <optgroup label="OpenRouter (hosted)"><option>openrouter / flux-1.1-pro</option><option>openrouter / gemini-image</option></optgroup></select></span></label>
          <label class="f">Quantisation<span class="inp"><select id="quant"><option>Q4_K · 3.6 GB</option><option>Q8_0 · 6.4 GB</option><option>BF16 · 12 GB</option></select></span></label>
        </div>
        <div class="blk"><div class="fl">Positive prompt<a class="link" id="more">View more ▾</a></div>
          <textarea id="pos" rows="5">Rolling hills at sunset, warm light, painterly</textarea></div>
        <div class="blk"><div class="fl">Negative prompt</div>
          <textarea id="neg" rows="2" placeholder="What to leave out: text, watermark, blurry, extra fingers…">blurry, watermark, text</textarea></div>
        <div class="blk two">
          <div class="slider"><div class="row"><span>Steps</span><b id="stv">8</b></div><input type="range" id="steps" min="1" max="100" value="8"><div class="row"><span>1</span><span>100</span></div></div>
          <div class="slider"><div class="row"><span>Guidance</span><b id="gdv">1.0</b></div><input type="range" id="guid" min="0" max="20" step="0.5" value="1"><div class="row"><span>0.0</span><span>20.0</span></div></div>
        </div>
        <div class="blk">
          <div class="two" style="grid-template-columns:auto 1fr auto;align-items:center">
            <b style="font-size:13px">Aspect ratio</b>
            <span class="inp"><select id="ar"><option value="1:1">Square (1:1)</option><option value="3:2">Landscape (3:2)</option><option value="2:3">Portrait (2:3)</option><option value="16:9">Wide (16:9)</option><option value="9:16">Tall (9:16)</option></select></span>
            <button class="chip" id="swap" title="Swap width and height">⇅</button>
          </div>
          <div class="dims" style="margin-top:10px">
            <span class="inp"><select id="w"><option>512</option><option>768</option><option selected>1024</option><option>1344</option></select></span>
            <button class="lock on" id="lock" title="Keep the aspect ratio">🔒</button>
            <span class="inp"><select id="h"><option>512</option><option>768</option><option selected>1024</option><option>1344</option></select></span>
          </div>
        </div>
        <div class="blk two">
          <label class="f">Images<span class="inp"><select id="n"><option>1</option><option>2</option><option>4</option><option>8</option></select></span></label>
          <label class="f">Seed<span class="inp"><input id="seed" placeholder="Random"></span></label>
        </div>
        <div class="blk"><details class="adv" id="adv"><summary>Advanced settings</summary>
          <div class="start"><div class="thumb" id="sthumb">No start image</div>
            <div style="flex:1"><button class="chip" id="spick">Choose start image…</button> <a class="link" id="sclear" hidden>Remove</a>
              <div class="note" style="margin-top:4px">Draws from this picture instead of from noise.</div></div></div>
          <div class="slider"><div class="row"><span>Strength</span><b id="strv">0.60</b></div><input type="range" id="str" min="0" max="1" step="0.05" value="0.6" disabled>
            <div class="row"><span>Keep the picture</span><span>Change it a lot</span></div></div>
          <div class="two" style="margin-top:12px"><label class="f">Sampler<span class="inp"><select><option>Euler</option><option>DPM++ 2M</option><option>UniPC</option></select></span></label>
            <label class="f">Scheduler<span class="inp"><select><option>Simple</option><option>Karras</option></select></span></label></div>
        </details></div>
        <div class="blk"><button class="primary gen" id="gen">Generate</button></div>
      </div>
    </div>
    <div>
      <div class="card stage">
        <div class="canvas"><div class="live" id="live">Preview</div><div class="pic" id="pic"><div class="sun"></div><div class="hill"></div><div class="hill b"></div></div>
          <div class="zoom" id="zoom"><button class="on">100%</button><button>Fit</button><button>Full size</button></div></div>
      </div>
      <div class="lbl" style="margin-top:16px">Queue</div>
      <div class="card list" id="queue" style="margin-bottom:0"></div>
      <div class="card gal"><div class="gh"><span class="lbl">Gallery</span><span class="spacer"></span><a class="link" id="delall">Delete all</a><span class="cnt" id="cnt"></span></div>
        <div class="grid" id="grid"></div></div>
    </div>
  </div>`;
const G = [
  "linear-gradient(#3b2a6b,#b9684f 70%,#f0a566)", "linear-gradient(#6aa7e0,#c9d9e8 60%,#4f7b6d)",
  "linear-gradient(#fbd3a0,#f0a566 70%,#c47a3a)", "linear-gradient(#0e1530,#1c2a55 70%,#0d1224)", "linear-gradient(#c8d8cc,#8fb09a 65%,#3f6b52)",
  "linear-gradient(#2b4a6f,#7a5c8f 60%,#e08a6a)", "linear-gradient(#f5e1c0,#d9a77a 60%,#8a5a44)",
];
registerPage({ id: "images", title: "Image Generation", nav: "Images", css, status: "Image Generation · Z-Image Turbo · local",
render(root, ctx) {
  root.innerHTML = html;
  const $ = id => root.querySelector("#" + id), toast = ctx.toast;
  let gallery = [0, 1, 2, 3, 4].map(i => ({ g: G[i], p: "Rolling hills at sunset, warm light, painterly", ar: "1:1" }));
  let sel = 0, queue = [], gid = 0, timer = null, hasStart = false, lockAr = true;
  const AR = { "1:1": [1, 1], "3:2": [3, 2], "2:3": [2, 3], "16:9": [16, 9], "9:16": [9, 16] };

  function shape(ar) { const [a, b] = AR[ar] || [1, 1];
    const p = $("pic"); p.style.aspectRatio = `${a}/${b}`; p.style.height = b >= a ? "92%" : "auto"; p.style.width = b >= a ? "auto" : "92%"; }
  function paint(g, ar) { $("pic").style.background = g; shape(ar); }
  function drawGrid() {
    $("cnt").textContent = gallery.length;
    $("grid").innerHTML = gallery.length ? gallery.map((x, i) => `<div class="g ${i === sel ? "on" : ""}" data-i="${i}" style="background:${x.g}"><span class="x" data-d="${i}" title="Delete">×</span></div>`).join("")
      : `<div class="empty">No pictures yet. Generate one.</div>`;
    $("grid").querySelectorAll(".g").forEach(el => el.onclick = e => {
      const d = e.target.closest("[data-d]");
      if (d) { gallery.splice(+d.dataset.d, 1); sel = Math.min(sel, gallery.length - 1); drawGrid(); if (gallery[sel]) paint(gallery[sel].g, gallery[sel].ar); return; }
      sel = +el.dataset.i; paint(gallery[sel].g, gallery[sel].ar); $("live").textContent = "Preview"; drawGrid(); });
  }
  function drawQueue() {
    $("queue").innerHTML = queue.length ? queue.map((q, i) => `<div class="qrow"><div class="mini" style="background:${q.g}"></div><div class="qi"><div>${q.p}</div>
      <div class="st">${i === 0 ? `Step ${Math.round(q.pct / 100 * q.steps)} of ${q.steps}` : "Waiting"} · ${q.w}×${q.h}</div><div class="bar"><i style="width:${i === 0 ? q.pct : 0}%"></i></div></div>
      <a data-c="${q.id}">Cancel</a></div>`).join("") : `<div class="qrow"><div class="qi st" style="margin:0">Nothing queued.</div></div>`;
    $("queue").querySelectorAll("[data-c]").forEach(a => a.onclick = () => { queue = queue.filter(q => q.id !== +a.dataset.c); toast("Picture cancelled"); drawQueue(); if (!queue.length) $("live").textContent = "Preview"; });
  }
  function tick() {
    const q = queue[0]; if (!q) return;
    q.pct = Math.min(100, q.pct + 100 / q.steps); $("live").textContent = `Live preview · step ${Math.round(q.pct / 100 * q.steps)}/${q.steps}`;
    $("pic").style.opacity = .35 + q.pct / 160; paint(q.g, q.ar);
    if (q.pct >= 100) { queue.shift(); gallery.unshift({ g: q.g, p: q.p, ar: q.ar }); sel = 0; $("pic").style.opacity = 1; $("live").textContent = "Done"; drawGrid(); }
    drawQueue();
  }
  $("conn").onclick = e => { const b = e.target.closest("button"); if (!b) return; $("conn").querySelectorAll("button").forEach(x => x.classList.toggle("on", x === b));
    $("mtag").textContent = b.dataset.c === "Local" ? $("model").value.split(" · ")[0] : "Remote PC · studio-pc"; if (b.dataset.c !== "Local") toast("Generating on your remote PC"); };
  $("model").onchange = () => { const v = $("model").value; $("mtag").textContent = v.split(" · ")[0]; const hosted = v.startsWith("openrouter");
    $("quant").disabled = hosted; $("minfo").textContent = hosted ? "Hosted by OpenRouter · uses your key sk-…a3f9" : "3 image models on this PC"; };
  $("folder").onclick = () => toast("Choose the folder that holds your image models."); $("orlink").onclick = () => toast("Paste an OpenRouter key (sk-…) in Remote API to use hosted models.");
  $("more").onclick = () => { const t = $("pos"); t.rows = t.rows === 5 ? 12 : 5; };
  $("steps").oninput = () => $("stv").textContent = $("steps").value;
  $("guid").oninput = () => $("gdv").textContent = (+$("guid").value).toFixed(1);
  $("str").oninput = () => $("strv").textContent = (+$("str").value).toFixed(2);
  $("ar").onchange = () => { if (!lockAr) return; const [a, b] = AR[$("ar").value], base = 1024; // width stays, height follows
    const pick = v => [...$("h").options].reduce((m, o) => Math.abs(o.value - v) < Math.abs(m.value - v) ? o : m);
    $("w").value = a >= b ? 1024 : pick(base * a / b).value; $("h").value = a >= b ? pick(base * b / a).value : 1024; shape($("ar").value); };
  $("swap").onclick = () => { const w = $("w").value; $("w").value = $("h").value; $("h").value = w;
    const [a, b] = AR[$("ar").value]; const k = Object.keys(AR).find(k => AR[k][0] === b && AR[k][1] === a); if (k) { $("ar").value = k; shape(k); } };
  $("lock").onclick = () => { lockAr = !lockAr; $("lock").classList.toggle("on", lockAr); $("lock").textContent = lockAr ? "🔒" : "🔓"; };
  $("spick").onclick = () => { hasStart = true; $("sthumb").classList.add("has"); $("sthumb").style.background = G[0]; $("sthumb").textContent = ""; $("str").disabled = false; $("sclear").hidden = false; toast("Start image: hills-sunset.png"); };
  $("sclear").onclick = () => { hasStart = false; $("sthumb").classList.remove("has"); $("sthumb").style.background = ""; $("sthumb").textContent = "No start image"; $("str").disabled = true; $("sclear").hidden = true; };
  $("zoom").onclick = e => { const b = e.target.closest("button"); if (b) $("zoom").querySelectorAll("button").forEach(x => x.classList.toggle("on", x === b)); };
  $("delall").onclick = () => { gallery = []; sel = 0; drawGrid(); toast("Gallery cleared"); };
  $("gen").onclick = () => {
    const p = $("pos").value.trim(); if (!p) { toast("Write a prompt first."); return; }
    const n = +$("n").value, steps = +$("steps").value;
    for (let i = 0; i < n; i++) queue.push({ id: ++gid, p: p.length > 60 ? p.slice(0, 60) + "…" : p, g: G[(gid * 3 + i) % G.length], pct: 0, steps: Math.min(steps, 12), w: $("w").value, h: $("h").value, ar: $("ar").value });
    toast(`${n} ${n > 1 ? "pictures" : "picture"} queued${hasStart ? " from your start image" : ""}`); drawQueue();
  };
  paint(G[0], "1:1"); drawGrid(); drawQueue();
  timer = setInterval(tick, 700);
  return () => clearInterval(timer);
} });
})();
