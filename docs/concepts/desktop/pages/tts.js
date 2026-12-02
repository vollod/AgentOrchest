(() => {
const css = `
.pg-tts .composer textarea { width:100%; min-height:230px; resize:vertical; border:0; outline:0; background:transparent; padding:18px 20px 8px; font-size:15px; line-height:1.6; }
.pg-tts .composer textarea::placeholder { color:var(--muted); }
.pg-tts .composer .meta { display:flex; align-items:center; gap:14px; padding:6px 14px 12px 20px; color:var(--muted); font-size:12px; }
.pg-tts .reader { display:none; padding:18px 20px 8px; font-size:15px; line-height:1.6; min-height:230px; }
.pg-tts .reader span { border-radius:4px; transition:background .2s; }
.pg-tts .reader span.now { background:color-mix(in srgb, var(--accent) 28%, transparent); }
.pg-tts .reader span.done { color:var(--muted); }

/* Player */
.pg-tts .player { margin-top:16px; padding:14px 18px; display:flex; align-items:center; gap:14px; }
.pg-tts .play { width:38px; height:38px; flex:none; border-radius:50%; border:0; background:var(--accent); color:var(--onaccent); cursor:pointer; display:grid; place-items:center; }
.pg-tts .play svg { width:16px; height:16px; fill:currentColor; }
.pg-tts .wave { flex:1; height:42px; display:flex; align-items:center; gap:2px; cursor:pointer; }
.pg-tts .wave i { flex:1; background:var(--line); border-radius:2px; min-width:2px; transition:background .15s; }
.pg-tts .wave i.p { background:var(--accent); }
.pg-tts .time { font:12px "JetBrains Mono", Consolas, monospace; color:var(--muted); min-width:88px; text-align:right; }
.pg-tts .status { color:var(--muted); font-size:12px; margin:8px 2px 0; min-height:18px; }

/* Export */
.pg-tts .export { margin-top:16px; padding:16px 18px; display:grid; grid-template-columns:1fr 1fr; gap:12px 16px; }
.pg-tts .exportrow { grid-column:1/-1; display:flex; align-items:center; gap:10px; flex-wrap:wrap; }
.pg-tts .exportrow .where { color:var(--muted); font-size:12px; flex:1; min-width:200px; font-family:"JetBrains Mono", Consolas, monospace; word-break:break-all; }
.pg-tts .panel { padding:16px; display:flex; flex-direction:column; gap:14px; }
.pg-tts .hist { margin-top:16px; }
.pg-tts .hist .item { display:flex; align-items:center; gap:10px; padding:8px 4px; border-top:1px solid var(--line); font-size:12.5px; }
.pg-tts .hist .item:first-of-type { border-top:0; }
.pg-tts .hist .item .n { flex:1; min-width:0; overflow:hidden; text-overflow:ellipsis; white-space:nowrap; font-family:"JetBrains Mono", Consolas, monospace; font-size:11.5px; }
.pg-tts .hist .item small { color:var(--muted); }
.pg-tts .mini { width:26px; height:26px; border-radius:50%; border:1px solid var(--line); background:transparent; cursor:pointer; display:grid; place-items:center; color:var(--text); }
.pg-tts .mini svg { width:10px; height:10px; fill:currentColor; }

.pg-tts .tthead { max-width:1240px; margin:0 auto 18px; }
.pg-tts .tthead .sub { margin-bottom:14px; }
.pg-tts .blend { display:grid; grid-template-columns:120px 1fr 50px; gap:8px 12px; align-items:center; font-size:13px; }
.pg-tts .blend b { font:12px "JetBrains Mono", Consolas, monospace; color:var(--muted); text-align:right; }
.pg-tts .clip { position:relative; margin:12px 0; background:var(--main); border:1px solid var(--line); border-radius:8px; padding:6px 8px; }
.pg-tts .wave.sm { height:46px; cursor:default; }
.pg-tts .clip .sel { position:absolute; top:3px; bottom:3px; border:1.5px solid var(--accent); border-radius:6px; background:color-mix(in srgb, var(--accent) 12%, transparent); pointer-events:none; }
.pg-tts .one { max-width:1240px; } .pg-tts .one > * { max-width:860px; }
.pg-tts .grid { display:grid; grid-template-columns:minmax(0,1fr) 300px; gap:24px; max-width:1240px; margin:0 auto; }
.pg-tts .export h3, .pg-tts .panel h3 { grid-column:1/-1; margin:0; font-size:12px; font-weight:600; letter-spacing:.05em; text-transform:uppercase; color:var(--muted); }
@media (max-width:1100px) { .pg-tts .grid { grid-template-columns:1fr; } } @media (max-width:760px) { .pg-tts .export, .pg-tts .form2 { grid-template-columns:1fr; } .pg-tts .grid > *, .pg-tts .card, .pg-tts .inp { min-width:0; } .pg-tts .meta, .pg-tts .addrow, .pg-tts .exportrow { flex-wrap:wrap; } .pg-tts .rng, .pg-tts .w240 { width:150px; } .pg-tts .set .srow { flex-wrap:wrap; } }
`;
const html = `
      <div id="page-voice">
      <div class="tthead">
        <h1>Text to Speech <span class="tag">TTS</span></h1>
        <p class="sub">Write something and hear it in your voices, and set how replies and calls are read. Everything that was in Settings › Voice now lives here.</p>
        <div class="tabs" id="ttabs">
          <button class="on" data-t="studio">Studio</button><button data-t="voices">Voices</button><button data-t="reading">Reading &amp; playback</button><button data-t="dictation">Dictation</button>
        </div>
      </div>
      <div class="grid tpanel" id="t-studio">
        <section>

          <div class="card composer">
            <textarea id="text" placeholder="Type or paste what you want spoken…">The storm rolled in just after midnight. Lightning lit the valley in long white sheets, and for a moment every window in the village glowed at once. Then the rain came, steady and warm, and the whole world went quiet.</textarea>
            <div class="reader" id="reader"></div>
            <div class="meta">
              <span id="count">0 words</span><span id="est">≈ 0:00</span>
              <span class="spacer"></span>
              <button class="chip" id="openTxt" title="Load a .txt or .md file">Open text file</button>
              <button class="chip" id="clear">Clear</button>
              <button class="speak" id="speak"><span id="speakLbl">Speak</span> <kbd>Ctrl+Enter</kbd></button>
            </div>
          </div>
          <div class="status" id="status">Ready. Kokoro is loaded.</div>

          <div class="card player">
            <button class="play" id="play" title="Play / pause" disabled><svg viewBox="0 0 16 16" id="playIcon"><path d="M4 2.5v11l9-5.5z"/></svg></button>
            <div class="wave" id="wave"></div>
            <div class="time" id="time">0:00 / 0:00</div>
          </div>

          <div class="card export">
            <h3>Export MP3</h3>
            <label class="f">File name
              <span class="inp" id="nameBox"><input id="name" spellcheck="false"><span class="suffix">.mp3</span></span>
              <span class="err" id="nameErr"></span>
            </label>
            <label class="f">Folder
              <span class="inp"><input id="folder" spellcheck="false" value="%APPDATA%\\Agent Orchestrator\\TTS_Output"><button class="chip" id="browse" style="padding:3px 8px">Browse…</button></span>
              <span class="err"><a class="link" id="resetFolder">Use the default folder</a></span>
            </label>
            <label class="f">Quality
              <span class="inp"><select id="kbps"><option>128 kbps</option><option selected>192 kbps</option><option>320 kbps</option></select></span>
            </label>
            <label class="f">After saving
              <span class="inp"><select><option>Stay here</option><option>Open the folder</option></select></span>
            </label>
            <div class="exportrow">
              <span class="where" id="where"></span>
              <button class="speak" id="export" disabled>Export MP3</button>
            </div>
          </div>
        </section>

        <aside>
          <div class="card panel">
            <h3>Voice</h3>
            <div class="seg" id="engine"><button data-e="kokoro" class="on">Kokoro</button><button data-e="chatterbox">Chatterbox</button></div>
            <label class="f">Voice
              <span class="inp"><select id="voice"></select></span>
            </label>
            <div id="sliders"></div>
            <div class="note" id="vnote"></div>
            <div style="display:flex; gap:12px; flex-wrap:wrap">
              <a class="link" id="resetV">Reset to the voice's settings</a>
              <a class="link" id="saveV">Save to this voice</a>
            </div>
            <div class="note">Make a new Chatterbox voice, blend Kokoro voices or download builds under <a class="link" data-goto="voices">Voices</a>.</div>
          </div>

          <div class="card panel hist">
            <h3>Recent exports</h3>
            <div id="hist"></div>
            <a class="link" id="openFolder">Open TTS_Output folder</a>
          </div>
        </aside>
      </div>

      <!-- VOICES: Kokoro builds, library, custom blends; Chatterbox runtime, voices, add a voice -->
      <div class="one tpanel" id="t-voices" hidden>
        <div class="seg small" id="vview"><button class="on" data-v="kokoro">Kokoro</button><button data-v="chatterbox">Chatterbox</button></div>

        <div id="vv-kokoro">
          <h2>Kokoro voice model</h2>
          <p class="sub2">Kokoro reads on this PC's processor, so nothing leaves the PC. Full quality sounds clearer; Compact is a third of the size. Each downloads only when you press Download.</p>
          <div class="card list">
            <div class="row2"><label class="radio"><input type="radio" name="kb" checked> <span><b>Full quality</b><span class="d"> · 325 MB · Downloaded, in use</span></span></label><div class="acts"><a>Delete</a></div></div>
            <div class="row2"><label class="radio"><input type="radio" name="kb"> <span><b>Compact</b><span class="d"> · 110 MB · Not downloaded</span></span></label><div class="acts"><a class="btnlike">Download</a></div></div>
          </div>

          <h2>Custom voices</h2>
          <p class="sub2">Blend two to four voices: each slider sets how much of that voice is in the mix. Hear it, name it and save it.</p>
          <div class="card pad">
            <div class="blend" id="blend"></div>
            <div class="addrow" style="margin:12px 0 0">
              <span class="inp" style="width:200px"><input placeholder="Custom voice name" value="Warm narrator"></span>
              <button class="chip">▶ Play</button><button class="chip">Add a voice</button><span class="spacer"></span><button class="speak">Save</button>
            </div>
          </div>

          <h2>Voice library</h2>
          <div class="addrow"><span class="inp" style="flex:1"><input id="libq" placeholder="Search voices (name, accent, gender)…"></span></div>
          <div class="card list" id="lib"></div>
        </div>

        <div id="vv-chatterbox" hidden>
          <h2>Chatterbox</h2>
          <div class="card list">
            <div class="row2"><div class="body"><div class="t">Chatterbox Turbo (lively voices, GPU)</div><div class="d">Installed · 3.4 GB · uses the graphics card</div></div><div class="acts"><a>Uninstall</a></div></div>
          </div>

          <h2>Chatterbox voices</h2>
          <p class="sub2">Each voice comes from 5 to 20 seconds of someone speaking clearly. Its Kokoro stand-in reads when Chatterbox can't.</p>
          <div class="card list" id="cblist"></div>

          <h2>Add a voice</h2>
          <div class="card pad">
            <div class="addrow"><button class="chip">From a file…</button><button class="chip">● Record</button><button class="chip">From this voice</button></div>
            <div class="clip"><div class="wave sm" id="clipwave"></div><div class="sel" style="left:12%;width:46%"></div></div>
            <div class="form2">
              <label class="f">Start<span class="inp"><input value="0:01.2"></span></label>
              <label class="f">Length<span class="inp"><input value="0:09.5"></span></label>
              <label class="f">Name<span class="inp"><input value="My voice"></span></label>
              <label class="f">Kokoro stand-in (reads when Chatterbox can't)<span class="inp"><select><option>af_heart</option><option>bm_george</option></select></span></label>
            </div>
            <div id="cbsliders"></div>
            <div class="note">Exaggeration and Cfg / pace are not used by Turbo yet.</div>
            <div class="addrow" style="margin:12px 0 0"><button class="chip">▶ The selection</button><button class="chip">▶ Preview</button><span class="spacer"></span><button class="chip">Cancel</button><button class="speak">Save</button></div>
          </div>
        </div>
      </div>

      <!-- READING & PLAYBACK: how replies and calls are read (was Speech output) -->
      <div class="one tpanel" id="t-reading" hidden>
        <h2 style="margin-top:6px">Speech output</h2>
        <p class="sub2">Reads replies and calls. Kokoro is light and runs on the processor; Chatterbox sounds livelier but needs its install and a GPU.</p>
        <div class="card pad set">
          <div class="srow"><span>Voice engine</span><div class="seg tiny"><button class="on">Kokoro</button><button>Chatterbox</button></div></div>
          <div class="srow"><span>Voice</span><span class="inp w240"><select><option>af_heart</option><option>Warm narrator (custom)</option><option>bm_george</option></select></span></div>
          <div class="srow"><span>Speed</span><span class="rng"><input type="range" min="0.5" max="2" step="0.05" value="1"><b>1.00×</b></span></div>
          <div class="srow"><span>Volume</span><span class="rng"><input type="range" min="0" max="1" step="0.05" value="1"><b>100%</b></span></div>
          <div class="srow"><span>Pause between sentences</span><span class="rng"><input type="range" min="0" max="1000" step="50" value="250"><b>250 ms</b></span></div>
          <div class="srow"><span>Speaker</span><span class="inp w240"><select><option>Windows default</option><option>Speakers (Realtek)</option><option>Headphones</option></select></span></div>
        </div>

        <h2>What gets read</h2>
        <div class="card pad set">
          <div class="srow"><span>Read replies aloud</span><input type="checkbox" class="sw"></div>
          <div class="srow"><span>Skip code blocks</span><input type="checkbox" class="sw" checked></div>
          <div class="srow"><span>Read headings</span><input type="checkbox" class="sw" checked></div>
          <div class="srow"><span>Read tables as "a table with N rows"</span><input type="checkbox" class="sw" checked></div>
          <div class="srow"><span>Read the thinking</span><input type="checkbox" class="sw"></div>
          <div class="srow"><span>Ask before reading more than (characters)</span><span class="inp w120"><input value="4000"></span></div>
          <div class="srow"><span>Interrupt by talking (use headphones)</span><input type="checkbox" class="sw"></div>
        </div>

        <h2>Voice per worker</h2>
        <p class="sub2">A worker can read with its own voice; the others use the voice above.</p>
        <div class="card pad set">
          <div class="srow"><span>Lead</span><span class="inp w240"><select><option>Same as the main voice</option><option>Narrator</option></select></span></div>
          <div class="srow"><span>Implementer</span><span class="inp w240"><select><option>Same as the main voice</option><option>am_michael</option></select></span></div>
          <div class="srow"><span>Reviewer</span><span class="inp w240"><select><option>Same as the main voice</option><option>bf_emma</option></select></span></div>
        </div>
      </div>

      <!-- DICTATION: speech to text (was Speech model + Microphone) -->
      <div class="one tpanel" id="t-dictation" hidden>
        <h2 style="margin-top:6px">Speech model</h2>
        <p class="sub2">Dictation turns your speech into text on this PC's processor with Parakeet (English), so nothing you say leaves the PC. It downloads only when you press Download.</p>
        <div class="card list"><div class="row2"><div class="body"><div class="t">Parakeet (English)</div><div class="d">Downloaded · 640 MB</div></div><div class="acts"><a>Delete</a></div></div></div>
        <h2>Microphone</h2>
        <p class="sub2">The microphone dictation and calls listen to. Windows default follows the one chosen in Windows' sound settings.</p>
        <div class="card pad set"><div class="srow"><span>Microphone</span><span class="inp w240"><select><option>Windows default</option><option>Microphone (USB)</option></select></span></div></div>
      </div>
      </div>
`;
registerPage({ id: "tts", title: "Text to Speech", nav: "Text to Speech", css, status: "Text to Speech · nothing leaves this PC",
render(root, ctx) {
root.innerHTML = html;
const $ = id => root.querySelector("#" + id), toast = ctx.toast;

// The user's saved setups (examples): Kokoro voices with the Voice settings' speed; Chatterbox voices with their own exaggeration, cfg, temperature
const voices = {
  kokoro: [{n:"af_heart (default)", speed:1.0},{n:"am_michael", speed:1.0},{n:"bf_emma", speed:0.95},{n:"am_fenrir", speed:1.1}],
  chatterbox: [{n:"Narrator", ex:0.45, cfg:0.5, temp:0.8},{n:"Chatterbox default", ex:0.5, cfg:0.5, temp:0.8},{n:"Trailer voice", ex:0.8, cfg:0.3, temp:0.9}]
};
let engine = "kokoro", cur = {};
const specs = {
  kokoro: [["speed","Speed",0.5,2,0.05,"×"]],
  chatterbox: [["ex","Exaggeration",0.25,2,0.05,""],["cfg","CFG / pace",0,1,0.05,""],["temp","Temperature",0.05,2,0.05,""]]
};
function fillVoices(){ $("voice").innerHTML = voices[engine].map((v,i)=>`<option value="${i}">${v.n}</option>`).join(""); loadVoice(); }
function loadVoice(){ cur = {...voices[engine][$("voice").value]}; drawSliders();
  $("vnote").textContent = engine==="kokoro" ? "Kokoro is quick: fine for long text." : "Chatterbox speaks in your cloned voice. Slower; long text is read sentence by sentence.";
  $("status").textContent = `Ready. ${engine==="kokoro"?"Kokoro":"Chatterbox"} · ${cur.n}.`; updateName(); }
function drawSliders(){ $("sliders").innerHTML = specs[engine].map(([k,l,mn,mx,st,u])=>
  `<div class="slider"><div class="row"><span>${l}</span><b id="v_${k}">${(+cur[k]).toFixed(2)}${u}</b></div><input type="range" min="${mn}" max="${mx}" step="${st}" value="${cur[k]}" data-k="${k}" data-u="${u}"></div>`).join("");
  $("sliders").querySelectorAll("input").forEach(r=>r.oninput=()=>{ cur[r.dataset.k]=+r.value; $("v_"+r.dataset.k).textContent=(+r.value).toFixed(2)+r.dataset.u; }); }
$("engine").onclick = e => { const b=e.target.closest("button"); if(!b) return; engine=b.dataset.e; $("engine").querySelectorAll("button").forEach(x=>x.classList.toggle("on",x===b)); fillVoices(); };
$("voice").onchange = loadVoice;
$("resetV").onclick = loadVoice;
$("saveV").onclick = () => toast(`Saved to “${cur.n}”. Replies and calls will use these settings too.`);

// Text stats
const sentences = t => (t.match(/[^.!?]+[.!?]*\s*/g)||[]).filter(s=>s.trim());
function stats(){ const t=$("text").value.trim(); const w=t?t.split(/\s+/).length:0; $("count").textContent=`${w} word${w===1?"":"s"} · ${t.length} characters`;
  const sec=Math.round(w/2.6/(cur.speed||1)); $("est").textContent=`≈ ${fmt(sec)}`; $("speak").disabled=!t; updateName(); }
$("text").oninput = stats;
$("clear").onclick = () => { $("text").value=""; stats(); };
$("openTxt").onclick = () => toast("Opens a .txt or .md file into the box.");
const fmt = s => `${Math.floor(s/60)}:${String(Math.floor(s%60)).padStart(2,"0")}`;

// Default file name: YYYY-MM-DD_HH-MM_<first words>
let nameTouched = false;
function slug(){ return $("text").value.trim().split(/\s+/).slice(0,4).join("-").replace(/[^\w-]+/g,"").slice(0,32) || "speech"; }
function stamp(){ const d=new Date(), p=n=>String(n).padStart(2,"0"); return `${d.getFullYear()}-${p(d.getMonth()+1)}-${p(d.getDate())}_${p(d.getHours())}-${p(d.getMinutes())}`; }
function updateName(){ if(!nameTouched) $("name").value = `${stamp()}_${slug()}`; checkName(); }
function checkName(){ const v=$("name").value; const bad=/[<>:"/\\|?*]/.test(v); $("nameBox").classList.toggle("bad",bad||!v.trim());
  $("nameErr").textContent = bad ? 'A file name can\'t contain < > : " / \\ | ? *' : !v.trim() ? "Empty: the default name will be used." : "";
  $("where").textContent = `${$("folder").value}\\${(v.trim()&&!bad)?v.trim():stamp()+"_"+slug()}.mp3`; }
$("name").oninput = () => { nameTouched = $("name").value !== ""; checkName(); };
$("folder").oninput = checkName;
$("browse").onclick = () => toast("Opens the Windows folder picker. The app remembers the folder you choose.");
$("resetFolder").onclick = () => { $("folder").value="%APPDATA%\\Agent Orchestrator\\TTS_Output"; checkName(); };

// Waveform + playback simulation (speaks with the browser's own voice so the concept can be heard)
const bars = 90; $("wave").innerHTML = Array.from({length:bars},()=>"<i></i>").join("");
const barEls = [...$("wave").children]; barEls.forEach(b=>b.style.height="8%");
let dur=0, pos=0, timer=null, playing=false, generated=false, sents=[];
function seedWave(){ barEls.forEach((b,i)=>b.style.height=(18+Math.abs(Math.sin(i*0.7)*50+Math.sin(i*0.23)*30)*0.8)+"%"); }
function drawPos(){ const k=dur?pos/dur:0; barEls.forEach((b,i)=>b.classList.toggle("p",i/bars<k)); $("time").textContent=`${fmt(pos)} / ${fmt(dur)}`;
  const idx=Math.min(sents.length-1, Math.floor(k*sents.length)); root.querySelectorAll("#reader span").forEach((s,i)=>{ s.className = playing||pos>0 ? (i<idx?"done":i===idx?"now":"") : ""; }); }
function showReader(on){ $("reader").style.display=on?"block":"none"; $("text").style.display=on?"none":"block"; }
function speak(){
  const t=$("text").value.trim(); if(!t) return; stop(); sents=sentences(t);
  $("reader").innerHTML = sents.map(s=>`<span>${s.replace(/</g,"&lt;")}</span>`).join(""); showReader(true);
  $("speak").disabled=true; $("speakLbl").textContent="Generating…"; let n=0;
  const step = () => { n++; $("status").textContent=`Generating sentence ${Math.min(n,sents.length)} of ${sents.length} with ${cur.n}…`;
    root.querySelectorAll("#reader span").forEach((s,i)=>s.className=i<n?"":"done");
    if(n<sents.length) setTimeout(step, engine==="chatterbox"?700:300); else ready(); };
  step();
}
function ready(){ generated=true; dur=Math.max(3,Math.round($("text").value.trim().split(/\s+/).length/2.6/(cur.speed||1))); pos=0; seedWave(); drawPos();
  $("play").disabled=false; $("export").disabled=false; $("speak").disabled=false; $("speakLbl").textContent="Speak again";
  $("status").textContent=`Ready: ${fmt(dur)} of speech. Playing…`; play(); }
function play(){ if(!generated) return; playing=true; $("playIcon").innerHTML='<path d="M4 2.5h3v11H4zM9 2.5h3v11H9z"/>';
  try { if(window.speechSynthesis){ speechSynthesis.cancel(); const u=new SpeechSynthesisUtterance($("text").value); u.rate=cur.speed||1; speechSynthesis.speak(u);} } catch(e){}
  timer=setInterval(()=>{ pos+=0.25; if(pos>=dur){ pos=dur; stop(true);} drawPos(); },250); }
function stop(ended){ playing=false; clearInterval(timer); $("playIcon").innerHTML='<path d="M4 2.5v11l9-5.5z"/>'; try{ speechSynthesis.cancel(); }catch(e){}
  if(ended){ $("status").textContent="Finished. Export it, or edit the text and speak again."; showReader(false); pos=0; drawPos(); } }
$("play").onclick = () => playing ? stop() : play();
$("wave").onclick = e => { if(!generated) return; const r=$("wave").getBoundingClientRect(); pos=dur*(e.clientX-r.left)/r.width; drawPos(); };
$("speak").onclick = speak;
$("text").addEventListener("keydown", e => { if(e.ctrlKey && e.key==="Enter"){ e.preventDefault(); speak(); } });
$("reader").onclick = () => { stop(); showReader(false); $("status").textContent="Editing. Speak again to regenerate."; };

// Export + history
const hist = [{n:"2026-11-28_21-40_Welcome-to-the-show", d:"0:42", v:"Trailer voice"},{n:"2026-11-27_09-15_Chapter-one-It-was", d:"6:10", v:"Narrator"}];
function drawHist(){ $("hist").innerHTML = hist.slice(0,5).map(h=>`<div class="item"><button class="mini" title="Play"><svg viewBox="0 0 16 16"><path d="M4 2.5v11l9-5.5z"/></svg></button><span class="n" title="${h.n}.mp3">${h.n}.mp3</span><small>${h.d}</small></div>`).join(""); }
$("export").onclick = () => { const bad=$("nameBox").classList.contains("bad") && $("name").value.trim(); if(bad){ toast("Fix the file name first."); return; }
  const n = $("name").value.trim() || `${stamp()}_${slug()}`; hist.unshift({n, d:fmt(dur), v:cur.n}); drawHist();
  toast(`Saved ${n}.mp3 · ${$("kbps").value} · ${fmt(dur)}`); nameTouched=false; updateName(); };
$("openFolder").onclick = () => toast("Opens the folder in File Explorer.");

// Text to Speech sub-tabs
function tab(t){ root.querySelectorAll("#ttabs button").forEach(b=>b.classList.toggle("on", b.dataset.t===t));
  root.querySelectorAll("#page-voice .tpanel").forEach(p=>p.hidden = p.id !== "t-"+t); if(t!=="studio") stop(); }
$("ttabs").onclick = e => { const b=e.target.closest("button"); if(b) tab(b.dataset.t); };
root.querySelectorAll("[data-goto]").forEach(a=>a.onclick=()=>tab(a.dataset.goto));
$("vview").onclick = e => { const b=e.target.closest("button"); if(!b) return; $("vview").querySelectorAll("button").forEach(x=>x.classList.toggle("on",x===b));
  $("vv-kokoro").hidden = b.dataset.v!=="kokoro"; $("vv-chatterbox").hidden = b.dataset.v!=="chatterbox"; };

// Kokoro library and blends
const lib = [["af_heart","American English · female"],["af_bella","American English · female"],["am_michael","American English · male"],["am_fenrir","American English · male"],
  ["bf_emma","British English · female"],["bm_george","British English · male"],["ef_dora","Spanish · female"],["ff_siwis","French · female"],["jf_alpha","Japanese · female"],["zm_yunxi","Mandarin · male"]];
function drawLib(){ const q=$("libq").value.toLowerCase(); const rows=lib.filter(v=>!q||(v[0]+v[1]).toLowerCase().includes(q));
  $("lib").innerHTML = rows.map(v=>`<div class="row2"><div class="body"><div class="t">${v[0]}</div><div class="d">${v[1]}</div></div><div class="acts"><a>Play</a><a data-use="${v[0]}">Use</a></div></div>`).join("") || `<div class="row2"><div class="d">No voice matches.</div></div>`;
  $("lib").querySelectorAll("[data-use]").forEach(a=>a.onclick=()=>toast(`${a.dataset.use} is now the main voice.`)); }
$("libq").oninput = drawLib; drawLib();
$("blend").innerHTML = [["af_heart",60],["bf_emma",40]].map(([n,w])=>`<span>${n}</span><input type="range" min="0" max="100" value="${w}" oninput="this.nextElementSibling.textContent=this.value+'%'"><b>${w}%</b>`).join("");

// Chatterbox voices and the add-a-voice form
const cbv = [["Narrator","Exaggeration 0.45 · Cfg 0.50 · Temperature 0.80 · stand-in af_heart"],["Chatterbox default","Exaggeration 0.50 · Cfg 0.50 · Temperature 0.80 · stand-in af_heart"],["Trailer voice","Exaggeration 0.80 · Cfg 0.30 · Temperature 0.90 · stand-in am_fenrir"]];
$("cblist").innerHTML = cbv.map(v=>`<div class="row2"><div class="body"><div class="t">${v[0]}</div><div class="d">${v[1]}</div></div><div class="acts"><a>▶ Preview</a><a>Edit</a><a>Delete</a></div></div>`).join("");
$("clipwave").innerHTML = Array.from({length:120},(_,i)=>`<i class="p" style="height:${12+Math.abs(Math.sin(i*0.5)*55+Math.sin(i*0.17)*25)*0.8}%"></i>`).join("");
$("cbsliders").innerHTML = [["Exaggeration",0.5,0.25,2],["Cfg / pace",0.5,0,1],["Temperature",0.8,0.05,2]].map(([l,v,mn,mx])=>
  `<div class="slider" style="margin-bottom:8px"><div class="row"><span>${l}</span><b>${v.toFixed(2)}</b></div><input type="range" min="${mn}" max="${mx}" step="0.05" value="${v}" oninput="this.previousElementSibling.lastChild.textContent=(+this.value).toFixed(2)"></div>`).join("");

// Reading & playback value labels
root.querySelectorAll("#t-reading .rng input").forEach((r,i)=>r.oninput=()=>{ const b=r.nextElementSibling; b.textContent = i===0 ? (+r.value).toFixed(2)+"×" : i===1 ? Math.round(r.value*100)+"%" : r.value+" ms"; });

fillVoices(); stats(); drawHist(); drawPos();
return () => stop();
} });
})();
