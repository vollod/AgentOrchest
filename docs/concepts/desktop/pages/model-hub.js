(() => {
const css = `
.pg-model-hub .one { max-width:1240px; }
.pg-model-hub .tabs { overflow:visible; }
.pg-model-hub .hw { display:flex; gap:8px; flex-wrap:wrap; margin:0 0 14px; }
.pg-model-hub .hw span { border:1px solid var(--line); background:var(--field); border-radius:99px; padding:3px 11px; font-size:12px; color:var(--muted); }
.pg-model-hub .hw b { color:var(--text); font-weight:600; margin-left:5px; }
.pg-model-hub .bar { display:flex; gap:10px; margin:14px 0; flex-wrap:wrap; }
.pg-model-hub .bar .inp { flex:1; min-width:220px; }
.pg-model-hub .bar .inp.fixed { flex:none; min-width:0; }
.pg-model-hub .bar .chip.on { background:var(--accent); color:var(--onaccent); border-color:var(--accent); }
.pg-model-hub .cols { display:grid; grid-template-columns:minmax(0,1fr) minmax(0,1.25fr); gap:16px; align-items:start; }
.pg-model-hub .mrow { display:flex; align-items:center; gap:12px; padding:11px 14px; border-top:1px solid var(--line); cursor:pointer; }
.pg-model-hub .mrow:first-child { border-top:0; }
.pg-model-hub .mrow:hover, .pg-model-hub .mrow.on { background:var(--raised); }
.pg-model-hub .mrow .av { width:30px; height:30px; flex:none; border-radius:8px; background:var(--accent); color:var(--onaccent); display:grid; place-items:center; font-weight:700; font-size:13px; }
.pg-model-hub .mrow .nm { flex:1; min-width:0; } .pg-model-hub .mrow .nm b { display:block; font-weight:600; font-size:13.5px; }
.pg-model-hub .mrow small, .pg-model-hub .meta { color:var(--muted); font-size:12px; }
.pg-model-hub .mrow .st { text-align:right; white-space:nowrap; }
.pg-model-hub .fit { font:600 11px Inter,sans-serif; border-radius:5px; padding:2px 7px; border:1px solid var(--line); }
.pg-model-hub .fit.ok { color:#3fb37f; border-color:currentColor; } .pg-model-hub .fit.part { color:#d9a441; border-color:currentColor; } .pg-model-hub .fit.no { color:#d9605c; border-color:currentColor; }
.pg-model-hub .det { padding:20px; }
.pg-model-hub .det h2 { margin:0 0 2px; }
.pg-model-hub .tags { display:flex; gap:6px; flex-wrap:wrap; align-items:center; margin:10px 0 14px; }
.pg-model-hub .tags .tag { margin:0; }
.pg-model-hub .save { display:flex; gap:8px; align-items:center; font-size:12.5px; color:var(--muted); margin-bottom:10px; }
.pg-model-hub .save code { color:var(--text); } .pg-model-hub .save .link { margin-left:auto; }
.pg-model-hub .var { display:flex; align-items:center; gap:10px; background:var(--main); border:1px solid var(--line); border-radius:10px; padding:8px 8px 8px 14px; }
.pg-model-hub .var select { background:transparent; border:0; color:var(--text); font-weight:600; outline:0; }
.pg-model-hub .var select option { background:var(--field); }
.pg-model-hub .var .sz { color:var(--accent); font-size:12.5px; }
.pg-model-hub .prog { height:6px; border-radius:6px; background:var(--line); overflow:hidden; margin-top:10px; }
.pg-model-hub .prog i { display:block; height:100%; width:0; background:var(--accent); transition:width .2s; }
.pg-model-hub .dl { margin-top:6px; font-size:12px; color:var(--muted); display:flex; gap:10px; align-items:center; }
.pg-model-hub .empty { padding:30px; text-align:center; color:var(--muted); }
@media (max-width:900px){ .pg-model-hub .cols { grid-template-columns:1fr; } }
`;
const models = [
  { id:"Qwen3.5-4B-GGUF", by:"unsloth", av:"Q", likes:"3.2K", dl:"410K", up:"6d ago", tags:["text-generation","Vision"], params:"4B", ctx:"262K", desc:"Small general model with vision. Runs well on most GPUs.", vars:[["Q4_K_M","2.7 GB",2.7],["Q6_K","3.5 GB",3.5],["Q8_0","4.5 GB",4.5]] },
  { id:"Phi-4-mini-GGUF", by:"bartowski", av:"P", likes:"980", dl:"220K", up:"2w ago", tags:["text-generation"], params:"3.8B", ctx:"128K", desc:"Compact reasoning model, good for quick answers.", vars:[["Q4_K_M","2.5 GB",2.5],["Q8_0","4.1 GB",4.1]] },
  { id:"Qwen2.5-Coder-3B-GGUF", by:"unsloth", av:"C", likes:"1.1K", dl:"150K", up:"1mo ago", tags:["text-generation","Code"], params:"3B", ctx:"32K", desc:"Code completion and edits. A good Implementer.", vars:[["Q4_K_M","1.9 GB",1.9],["Q6_K","2.5 GB",2.5]] },
  { id:"Qwen3.8-480B-GGUF", by:"unsloth", av:"Q", likes:"1.4K", dl:"61K", up:"28d ago", tags:["text-generation","Vision","Gated"], params:"480B", ctx:"262K", desc:"Run it with llama.cpp on your own machine. Needs far more memory than most PCs have.", vars:[["UD-Q4_K_XL","276 GB",276]] },
  { id:"Tiny-1B-GGUF", by:"zyxlab", av:"Z", likes:"12", dl:"1.3M", up:"1mo ago", tags:["text-generation"], params:"1B", ctx:"8K", desc:"Very small model for tests.", vars:[["Q8_0","1.1 GB",1.1]] },
];
const VRAM = 16;
const fit = g => g <= VRAM * 0.8 ? ["ok","Fits"] : g <= VRAM * 1.5 ? ["part","Partly on CPU"] : ["no","Too large"];
registerPage({ id:"model-hub", title:"Model Hub", nav:"Model Hub", css, status:"Model Hub · downloads go to the Hugging Face cache",
render(root, ctx) {
root.innerHTML = `<div class="one">
  <h1>Model hub</h1><p class="sub" style="margin-bottom:10px">Discover and download models locally.</p>
  <div class="hw"><span>VRAM<b>16 GB</b></span><span>RAM<b>64 GB</b></span><span>CPU<b>20 threads</b></span><span>Folder<b>...\\huggingface\\hub</b></span></div>
  <div class="tabs" id="tabs"><button class="on" data-t="browse">Browse</button><button data-t="inst">Installed · <span id="ic">1</span></button></div>
  <div id="browse">
    <div class="bar">
      <span class="inp">${icon("search")}<input id="q" placeholder="Search GGUF models on Hugging Face"><button class="iconbtn" id="qx" title="Clear search" hidden>${icon("close")}</button></span>
      <button class="chip" id="fits" title="Hide models whose smallest weights are larger than this GPU's memory">Fits my GPU</button>
      <span class="inp fixed"><select id="kind"><option>Text &amp; vision</option><option>Text only</option><option>Image</option><option>Speech</option></select></span>
      <span class="inp fixed"><select id="sort"><option>Trending</option><option>Most downloads</option><option>Most likes</option><option>Recently updated</option></select></span>
    </div>
    <div class="cols"><div class="card" id="list"></div><div class="card det" id="det"></div></div>
  </div>
  <div id="inst" hidden><div class="card list" id="ilist" style="margin-top:14px"></div></div>
</div>`;
const $ = s => root.querySelector(s);
const installed = [{ name:"Qwen3.5-4B", q:"Q4_K_M", size:"2.7 GB", used:"Lead, Voice" }];
let sel = models[0], vi = 0, onlyFit = false, timer = null;
function drawList(){
  const q = $("#q").value.toLowerCase(); $("#qx").hidden = !q;
  const rows = models.filter(m => (!q || m.id.toLowerCase().includes(q)) && (!onlyFit || m.vars[0][2] <= VRAM));
  $("#list").innerHTML = rows.length ? rows.map(m => { const f = fit(m.vars[0][2]);
    return `<div class="mrow${m === sel ? " on" : ""}" data-i="${models.indexOf(m)}"><div class="av">${m.av}</div><div class="nm"><b>${m.id}</b><small>${m.by}</small></div><div class="st"><span class="fit ${f[0]}">${f[1]}</span><br><small>${m.likes} likes · ${m.dl}</small></div></div>`; }).join("")
    : `<div class="empty">No models match.</div>`;
  $("#list").querySelectorAll(".mrow").forEach(r => r.onclick = () => { clearInterval(timer); sel = models[+r.dataset.i]; vi = 0; drawList(); drawDet(); });
}
function drawDet(){
  const m = sel, v = m.vars[vi], f = fit(v[2]);
  $("#det").innerHTML = `<h2>${m.id}</h2><div class="meta">${m.by} · <a class="link">Open on Hugging Face</a> · <a class="link" id="cid">Copy id</a></div>
  <div class="tags">${m.tags.map(t => `<span class="tag">${t}</span>`).join("")}<span class="fit ${f[0]}">${f[1]} on 16 GB</span></div>
  <div class="save">Save to <code>...\\huggingface\\hub</code><a class="link" id="chg">Change…</a></div>
  <div class="var"><select id="vsel" title="Choose the weights">${m.vars.map((x,i) => `<option value="${i}"${i===vi?" selected":""}>${x[0]}</option>`).join("")}</select><span class="tag">GGUF</span><span class="sz">${v[1]}</span><span class="spacer"></span><button class="primary" id="dl">Download</button></div>
  <div id="dlbox"></div>
  <div class="meta" style="margin:10px 0 14px">Updated ${m.up} · ${v[1]} download · ${m.dl} downloads · ${m.likes} likes · ${m.params} params · ${m.ctx} context</div>
  <h2 style="font-size:18px">${m.id.replace("-GGUF","")}</h2><p class="sub2">${m.desc}</p>`;
  $("#vsel").onchange = e => { vi = +e.target.value; drawDet(); };
  $("#cid").onclick = () => ctx.toast("Copied " + m.by + "/" + m.id);
  $("#chg").onclick = () => ctx.toast("Choose where to save models…");
  $("#dl").onclick = () => startDl(m, v);
}
function startDl(m, v){
  const box = $("#dlbox"), btn = $("#dl"); let p = 0; btn.disabled = true; btn.textContent = "Downloading…";
  box.innerHTML = `<div class="prog"><i></i></div><div class="dl"><span id="pt">0%</span><span class="spacer"></span><button class="chip" id="cx" title="Cancel the download">Cancel</button></div>`;
  $("#cx").onclick = () => { clearInterval(timer); box.innerHTML = `<div class="dl">Cancelled. <a class="link" id="rt">Retry</a></div>`; btn.disabled = false; btn.textContent = "Download"; $("#rt").onclick = () => startDl(m, v); };
  timer = setInterval(() => { p += 7; const bar = $(".prog i"); if (!bar) return clearInterval(timer);
    if (p >= 100) { clearInterval(timer); box.innerHTML = `<div class="dl">${icon("check")} Downloaded</div>`; btn.textContent = "Downloaded";
      installed.push({ name:m.id.replace("-GGUF",""), q:v[0], size:v[1], used:"" }); $("#ic").textContent = installed.length; ctx.toast(m.id + " downloaded"); return; }
    bar.style.width = p + "%"; $("#pt").textContent = p + "% of " + v[1]; }, 250);
}
function drawInst(){
  $("#ilist").innerHTML = installed.map((x,i) => `<div class="row2"><div class="body"><div class="t">${x.name} <span class="tag">${x.q}</span></div><div class="d">${x.size}${x.used ? " · in use by " + x.used : " · not assigned"}</div></div><div class="acts"><a data-u="${i}">Use in…</a><a data-rm="${i}">Remove</a></div></div>`).join("") || `<div class="empty">Nothing installed yet.</div>`;
  $("#ilist").querySelectorAll("[data-u]").forEach(a => a.onclick = () => ctx.go("model-settings"));
  $("#ilist").querySelectorAll("[data-rm]").forEach(a => a.onclick = () => { installed.splice(+a.dataset.rm, 1); $("#ic").textContent = installed.length; drawInst(); ctx.toast("Removed"); });
}
root.querySelectorAll("#tabs button").forEach(b => b.onclick = () => { root.querySelectorAll("#tabs button").forEach(x => x.classList.toggle("on", x === b)); $("#browse").hidden = b.dataset.t !== "browse"; $("#inst").hidden = b.dataset.t !== "inst"; if (b.dataset.t === "inst") drawInst(); });
$("#q").oninput = drawList; $("#qx").onclick = () => { $("#q").value = ""; drawList(); };
$("#fits").onclick = e => { onlyFit = !onlyFit; e.currentTarget.classList.toggle("on", onlyFit); drawList(); };
drawList(); drawDet();
return () => clearInterval(timer);
} });
})();
