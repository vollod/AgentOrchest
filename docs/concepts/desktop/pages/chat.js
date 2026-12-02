(() => {
const code = [
  '<span class="k">import</span> requests',
  '',
  '<span class="k">def</span> <span class="f">forecast</span>(lat: <span class="k">float</span>, lon: <span class="k">float</span>) -> <span class="k">dict</span>:',
  '    url = <span class="s">"https://api.open-meteo.com/v1/forecast"</span>',
  '    params = {<span class="s">"latitude"</span>: lat, <span class="s">"longitude"</span>: lon, <span class="s">"daily"</span>: <span class="s">"temperature_2m_max,temperature_2m_min"</span>}',
  '    <span class="k">return</span> requests.<span class="f">get</span>(url, params=params, timeout=<span class="n">10</span>).<span class="f">json</span>()'];

const html = `
<div class="convhead">
  <span class="mode">CHAT</span>
  <label class="tg"><input type="checkbox" class="sw" id="think"> View thinking</label>
  <div class="ctxcard" id="ctx" title="What fills the context">Context <small>▸</small><span class="ring" style="--p:22"></span>
    <div class="ctxpop" id="ctxpop" hidden>
      <div class="r">Qwen3.5-4B · 32k context<b>7.1k used</b></div>
      <div class="bar"><i style="width:4%;background:var(--accent)"></i><i style="width:8%;background:var(--accent2)"></i><i style="width:10%;background:var(--muted)"></i></div>
      <div class="r"><i style="background:var(--accent)"></i>System prompt<b>1.2k</b></div>
      <div class="r"><i style="background:var(--accent2)"></i>Tools<b>2.8k</b></div>
      <div class="r"><i style="background:var(--muted)"></i>Messages<b>3.1k</b></div>
      <div class="r"><i style="background:var(--line)"></i>Free<b>24.9k</b></div>
    </div>
  </div>
</div>
<div class="thread"><div class="col" id="col">
  <div class="umsg"><div class="bubble">Which free weather API should I use for a small dashboard? Compare a few.</div>
    <div class="stamp">31 minutes ago ${icon("copy")}</div></div>
  <div class="who">Lead</div>
  <div class="thinking" id="thinking" hidden>
    <details class="fold"><summary><span class="ftag">THOUGHT</span><span class="ft">for 6 seconds</span></summary>
      <div class="fb">The user wants free and simple. Open-Meteo needs no key; MET Norway needs a User-Agent; OpenWeatherMap needs a key. A table compares them best, then a short fetch example.</div></details>
  </div>
  <details class="fold" style="margin-bottom:12px"><summary><span class="ftag">TOOL</span><span class="fn">web_search</span><code class="ft">{"query":"free weather api no key hourly forecast"}</code><span class="ok">${icon("check")}</span></summary>
    <div class="fb mono">5 results · open-meteo.com, api.met.no, openweathermap.org, …</div></details>
  <div class="md">
    <h2>Picking a weather API</h2>
    <p>For a small dashboard you want <b>free, no-key</b> access and an hourly forecast. Three good options:</p>
    <ol><li><b>Open-Meteo</b>: free, no API key, hourly and daily forecasts.</li>
      <li><b>MET Norway</b>: free, needs a <code>User-Agent</code> header, very accurate in Europe.</li>
      <li><b>OpenWeatherMap</b>: generous free tier, key required.</li></ol>
    <table><tr><th>API</th><th>Key needed</th><th>Forecast range</th><th>Rate limit</th></tr>
      <tr><td>Open-Meteo</td><td>No</td><td>16 days</td><td>10,000 / day</td></tr>
      <tr><td>MET Norway</td><td>No</td><td>9 days</td><td>20 / sec</td></tr>
      <tr><td>OpenWeatherMap</td><td>Yes</td><td>8 days</td><td>1,000 / day</td></tr></table>
    <h3>A first fetch</h3>
    <div class="cb"><div class="h">${icon("braces")} python <button id="copy">${icon("copy")} Copy</button></div>
      <pre>${code.map(l => `<span class="l">${l || " "}</span>`).join("")}</pre></div>
    <blockquote>Cache each reply for ten minutes: the forecast changes slowly, and your dashboard stays fast.</blockquote>
    <p>Want me to sketch the 7-day chart next?</p>
  </div>
  <div class="meta">31 minutes ago ${icon("copy")} ${icon("speaker")} <span>38 tok/s</span></div>
</div></div>
<div class="composer"><div class="cbox">
  <div class="in"><button class="iconbtn" title="Attach" id="attach">${icon("plus")}</button>
    <textarea id="msg" placeholder="Enter to send, Shift+Enter for a new line"></textarea>
    <button class="iconbtn" title="Dictate" id="mic">${icon("mic")}</button></div>
  <div class="cchips" id="chips">
    <button class="cc">${icon("eye")} Vision</button><button class="cc">${icon("globe")} Search</button>
    <button class="cc">${icon("braces")} Tools</button><button class="cc">${icon("image")} Image Gen ▾</button>
    <span class="spacer"></span>
    <span class="cc">Effort: <select><option>Default</option><option>Low</option><option>Medium</option><option>High</option></select></span>
    <span class="cc">To: <select><option>Lead</option><option>Implementer</option><option>Reviewer</option></select></span>
  </div>
</div></div>`;

registerPage({ id: "chat", title: "Picking a weather API ▾", nav: null,
  render(root, ctx) {
    root.classList.add("conv"); root.innerHTML = html;
    const $ = id => root.querySelector("#" + id);
    $("think").onchange = () => $("thinking").hidden = !$("think").checked;
    $("ctx").onclick = e => { if (!e.target.closest("#ctxpop")) $("ctxpop").hidden = !$("ctxpop").hidden; };
    $("copy").onclick = () => ctx.toast("Copied the code.");
    $("attach").onclick = () => ctx.toast("Attach a file or picture.");
    $("mic").onclick = () => ctx.toast("Listening… (dictation with Parakeet, on this PC)");
    $("chips").onclick = e => { const b = e.target.closest("button.cc"); if (b) b.classList.toggle("on"); };
    $("msg").onkeydown = e => {
      if (e.key !== "Enter" || e.shiftKey) return; e.preventDefault();
      const t = $("msg").value.trim(); if (!t) return;
      const m = document.createElement("div"); m.className = "umsg";
      m.innerHTML = `<div class="bubble"></div><div class="stamp">just now ${icon("copy")}</div>`;
      m.firstChild.textContent = t; $("col").append(m); $("msg").value = "";
      m.scrollIntoView({ behavior: "smooth" }); ctx.toast("Concept only: nothing is sent.");
    };
  } });
})();
