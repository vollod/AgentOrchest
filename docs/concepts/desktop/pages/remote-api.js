(() => {
const css = `
.pg-remote-api .one { max-width:860px; }
.pg-remote-api .grid3 { display:grid; grid-template-columns:1fr 1.5fr 1fr; gap:12px; margin:14px 0; }
.pg-remote-api .keystat { font-size:12px; margin-top:2px; } .pg-remote-api .keystat.bad { color:#d9a441; } .pg-remote-api .keystat.ok { color:#3fb37f; }
.pg-remote-api .keyrow { display:flex; gap:10px; margin-top:8px; }
.pg-remote-api .keyrow .inp { flex:1; }
.pg-remote-api .mrow { display:grid; grid-template-columns:28px 1fr auto 28px; gap:10px; align-items:center; padding:7px 14px; border-top:1px solid var(--line); cursor:pointer; }
.pg-remote-api .mrow:first-child { border-top:0; } .pg-remote-api .mrow:hover, .pg-remote-api .mrow.on { background:var(--raised); }
.pg-remote-api .mrow .av { width:24px; height:24px; border-radius:6px; background:var(--accent); color:var(--onaccent); display:grid; place-items:center; font-size:11px; font-weight:700; }
.pg-remote-api .mrow small { color:var(--muted); margin-left:6px; }
.pg-remote-api .star { border:0; background:transparent; color:var(--muted); cursor:pointer; font-size:16px; } .pg-remote-api .star.on { color:var(--accent); }
.pg-remote-api table { width:100%; border-collapse:collapse; font-size:12.5px; }
.pg-remote-api th { text-align:right; color:var(--muted); font-weight:500; padding:6px 8px; } .pg-remote-api td { text-align:right; padding:7px 8px; border-top:1px solid var(--line); font-family:"JetBrains Mono",Consolas,monospace; font-size:12px; }
.pg-remote-api th:nth-child(-n+2), .pg-remote-api td:nth-child(-n+2) { text-align:left; font-family:Inter,sans-serif; }
.pg-remote-api .sh { display:inline-block; width:8px; height:8px; border-radius:50%; margin-left:8px; }
.pg-remote-api .spend { display:flex; gap:20px; padding:14px 18px; align-items:center; flex-wrap:wrap; }
.pg-remote-api .spend b { font-family:"Newsreader",serif; font-size:22px; font-weight:500; }
.pg-remote-api .spend .bar { flex:1; min-width:160px; height:6px; border-radius:6px; background:var(--line); overflow:hidden; } .pg-remote-api .spend .bar i { display:block; height:100%; width:18%; background:var(--accent); }
.pg-remote-api h2 { margin-top:26px; }
.pg-remote-api .opts { display:flex; gap:18px; align-items:center; flex-wrap:wrap; margin-top:12px; }
.pg-remote-api .opts label { display:flex; gap:8px; align-items:center; font-size:12.5px; color:var(--muted); }
@media (max-width:760px){ .pg-remote-api .grid3 { grid-template-columns:1fr; } }
`;
const models = [["A","Acme: Cheap","acme/cheap","131K"],["A","Acme: Free","acme/free","131K"],["O","OpenAI: GPT-4o-mini","openai/gpt-4o-mini","128K"],["Q","Qwen: Qwen3 Coder","qwen/qwen3-coder","262K"],["Z","Z.ai: GLM 5.3 Flash","z-ai/glm-5.3-flash","1.05M"]];
const provs = [["Relace","fp4","$0.0285","$0.0923","-","93.3","ok"],["OpenInference","fp4","$0.03","$0.22","86","100","bad"],["GMICloud","fp8","$0.06","$0.44","-","99.5","mid"]];
const shade = { ok:"#3fb37f", mid:"#d9a441", bad:"#d9605c" };
registerPage({ id:"remote-api", title:"Remote API", nav:"Remote API", css, status:"Remote API · keys are encrypted for your Windows account",
render(root, ctx) {
root.innerHTML = `<div class="one">
  <h1>Remote API</h1>
  <p class="sub">Run a worker on an OpenAI-compatible service instead of this computer. Paste the API key below (kept encrypted for your Windows account) or set it as an environment variable. <a class="link" id="kh">Key help</a></p>
  <div class="grid3">
    <label class="f">Service<span class="inp"><select id="svc"><option>OpenRouter</option><option>OpenAI</option><option>Custom…</option></select></span></label>
    <label class="f">Base URL<span class="inp"><input id="url" value="https://openrouter.ai/api/v1"></span></label>
    <label class="f">API key variable<span class="inp"><input id="var" value="OPENROUTER_API_KEY"></span><span class="keystat bad" id="ks">Key not set. See Key help</span></label>
  </div>
  <div class="lbl">API key</div>
  <p class="note">Kept encrypted for your Windows account in the app's data folder and sent only to the selected service. A key saved here wins over the variable. Save several under different names and switch with the saved-keys menu.</p>
  <div class="keyrow"><span class="inp"><input id="key" type="password" placeholder="sk-…"></span></div>
  <div class="keyrow"><span class="inp"><select id="keys" title="Saved keys"><option>Default</option></select></span><button class="chip" id="save">Save key</button></div>

  <h2>Model</h2>
  <div class="addrow"><span class="inp" style="flex:1">${icon("search")}<input id="ms" placeholder="Search models"></span><button class="chip" id="load">Load models</button></div>
  <div class="card" id="ml"></div><p class="note" id="mc" style="margin-top:6px"></p>
  <div class="lbl" style="margin-top:14px">Model id</div><p class="note">What the worker's config gets: the model picked or entered above.</p>
  <div class="addrow"><span class="inp" style="flex:1"><input id="mid" value="z-ai/glm-5.3-flash"></span><button class="chip" id="cp">Copy</button><button class="primary sm" id="apply">Apply</button></div>

  <h2>Providers</h2>
  <p class="note">Tick providers to use only those, in the order ticked (no fallbacks). Nothing ticked: OpenRouter picks any provider. The dot is the provider's data policy: green = private, amber = may keep prompts, red = may train on them.</p>
  <div class="opts"><label>Vision only <input type="checkbox" class="sw"></label><label>Cheapest <input type="checkbox" class="sw" checked></label><label>Max in $/M <span class="inp" style="width:90px"><input value="0.5" title="US dollars per million tokens, such as 0.3; empty: no cap"></span></label><label>Use :floor <input type="checkbox" class="sw"></label></div>
  <div class="card" style="margin-top:10px;padding:4px 10px"><table><thead><tr><th></th><th>Provider</th><th>Quant.</th><th>In $/M</th><th>Out $/M</th><th>tok/s</th><th>Uptime</th></tr></thead><tbody id="pt"></tbody></table></div>
  <div class="addrow" style="margin-top:8px"><span class="note" id="order" style="flex:1"></span><a class="link" id="clr">Clear</a></div>

  <h2>Spend</h2>
  <div class="card spend"><div><div class="lbl" style="margin:0">This month</div><b>$1.84</b></div><div class="bar"><i></i></div><div class="note">of $10.00 cap · 3 workers · resets 1 Dec</div></div>
</div>`;
const $ = s => root.querySelector(s);
const fav = new Set(["qwen/qwen3-coder"]), picked = [];
let sel = "z-ai/glm-5.3-flash";
function drawM(){ const q = $("#ms").value.toLowerCase(); const rows = models.filter(m => !q || (m[1] + m[2]).toLowerCase().includes(q));
  $("#ml").innerHTML = rows.map(m => `<div class="mrow${m[2] === sel ? " on" : ""}" data-id="${m[2]}"><div class="av">${m[0]}</div><div>${m[1]}<small>${m[2]}</small></div><small>${m[3]}</small><button class="star${fav.has(m[2]) ? " on" : ""}" data-f="${m[2]}" title="Favourite">${fav.has(m[2]) ? "★" : "☆"}</button></div>`).join("");
  $("#mc").textContent = `${rows.length} of ${models.length} models · 2 over your price cap hidden`;
  $("#ml").querySelectorAll(".mrow").forEach(r => r.onclick = e => { const id = e.target.dataset.f; if (id) { fav.has(id) ? fav.delete(id) : fav.add(id); ctx.toast(fav.has(id) ? "Added to favourites" : "Removed from favourites"); } else { sel = r.dataset.id; $("#mid").value = sel; } drawM(); }); }
function drawP(){ $("#pt").innerHTML = provs.map((p,i) => { const n = picked.indexOf(i);
  return `<tr><td><button class="chip" data-p="${i}" style="padding:1px 9px">${n < 0 ? "·" : n + 1}</button></td><td>${p[0]}<span class="sh" style="background:${shade[p[6]]}"></span></td><td>${p[1]}</td><td>${p[2]}</td><td>${p[3]}</td><td>${p[4]}</td><td>${p[5]}</td></tr>`; }).join("");
  $("#pt").querySelectorAll("[data-p]").forEach(b => b.onclick = () => { const i = +b.dataset.p, n = picked.indexOf(i); n < 0 ? picked.push(i) : picked.splice(n, 1); drawP(); });
  $("#order").textContent = picked.length ? "Only, in this order: " + picked.map(i => provs[i][0]).join(" → ") : "Nothing ticked: any provider."; }
$("#ms").oninput = drawM; $("#clr").onclick = () => { picked.length = 0; drawP(); };
$("#kh").onclick = () => ctx.toast("Get a key from the service's website, then paste it here.");
$("#save").onclick = () => { if (!$("#key").value.trim()) return ctx.toast("Paste a key first"); $("#key").value = ""; const s = $("#ks"); s.className = "keystat ok"; s.textContent = "Key saved (sk-…a9f2)"; ctx.toast("Key saved, encrypted"); };
$("#load").onclick = () => ctx.toast("Loaded 8 models"); $("#cp").onclick = () => ctx.toast("Copied " + $("#mid").value);
$("#apply").onclick = () => ctx.toast("Applied to the LEAD worker");
drawM(); drawP();
} });
})();
