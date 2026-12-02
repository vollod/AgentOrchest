(() => {
const html = `
      <div class="one">
        <h1>Memory &amp; Knowledge</h1>
        <p class="sub">What local models know about you, and what your feeds said. Used in chat with models on this PC only, never sent to hosted models.
          <span class="jump"><a class="link" data-jump="mem">Memory</a> · <a class="link" data-jump="know">Knowledge</a></span></p>

        <h2 id="mem">Memory</h2>
        <p class="sub2">Facts, preferences and decisions the models remember between chats.</p>
        <div class="addrow">
          <span class="inp" style="width:150px"><select id="mtype"><option>fact</option><option>preference</option><option>decision</option><option>wording</option></select></span>
          <span class="inp" style="flex:1"><input id="mtext" placeholder="Something to remember…"></span>
          <button class="chip" id="madd">Add</button>
        </div>
        <div class="lbl" id="mcount"></div>
        <div class="card list" id="mlist"></div>

        <h2 id="know">Knowledge</h2>
        <p class="sub2">What the feeds you follow said, fetched when you press Fetch now. Local models can quote it in chat, with its source and date.</p>
        <div class="lbl">Feeds</div>
        <div class="card list" id="flist"></div>
        <div class="addrow">
          <span class="inp" style="flex:1"><input id="furl" placeholder="https://… (RSS or any page)"></span>
          <button class="chip" id="fadd">Add URL</button><button class="chip" id="fetch">Fetch now</button>
        </div>
        <div class="lbl">Claims, newest first</div>
        <div class="addrow"><span class="inp" style="flex:1"><input id="csearch" placeholder="Search what the feeds said…"></span></div>
        <div class="card list" id="clist"></div>
      </div>
`;
registerPage({ id: "mk", title: "Memory & Knowledge", nav: "Memory & Knowledge", status: "Memory & Knowledge · nothing leaves this PC",
render(root, ctx) {
root.innerHTML = html;
// Memory & Knowledge sample data (the README's sample user)
const mem = [["wording","Keep it simple, ship it, then polish."],["fact","Uses a dark theme in every editor"],["decision","Uses Open-Meteo for forecasts","Reason: free and needs no API key"],
  ["preference","Likes short answers with a code example"],["preference","Prefers Python for scripts"],["fact","Works on a weather dashboard project"]];
const feeds = [["BBC News - World","https://feeds.bbci.co.uk/news/world/rss.xml"],["Hacker News","https://news.ycombinator.com/rss"]];
const claims = [["BBC News - World","Coastal cities expand flood defences ahead of winter storms","Several port cities are raising sea walls and adding pumping stations after a record autumn tide.","https://www.bbc.co.uk/news/world-0001"],
  ["Hacker News","Show HN: A tiny weather dashboard in 200 lines of JavaScript","","https://news.ycombinator.com/item?id=1000001"],
  ["BBC News - World","Rail link between two capitals reopens after five-year rebuild","The upgraded line cuts the journey time by almost an hour, operators say.","https://www.bbc.co.uk/news/world-0002"],
  ["Hacker News","Running small language models on a laptop GPU","","https://news.ycombinator.com/item?id=1000002"]];
const $ = id => root.querySelector("#" + id), toast = ctx.toast;
const esc = s => s.replace(/[&<>"]/g, c => ({"&":"&amp;","<":"&lt;",">":"&gt;",'"':"&quot;"}[c]));
function drawMem(){ $("mcount").textContent = `${mem.length} items`;
  $("mlist").innerHTML = mem.map((m,i)=>`<div class="row2"><div class="body"><div class="k">${m[0].toUpperCase()} · Added 29 Nov 2026</div><div class="t">${esc(m[1])}</div>${m[2]?`<div class="d">${esc(m[2])}</div>`:""}</div><div class="acts"><a>Edit</a><a data-del="${i}">Delete</a></div></div>`).join("");
  $("mlist").querySelectorAll("[data-del]").forEach(a=>a.onclick=()=>{ mem.splice(+a.dataset.del,1); drawMem(); }); }
function drawFeeds(){ $("flist").innerHTML = feeds.map((f,i)=>`<div class="row2"><div class="body"><div class="t">${esc(f[0])}</div><div class="d">${esc(f[1])}</div></div><div class="acts"><a data-rm="${i}">Remove</a></div></div>`).join("");
  $("flist").querySelectorAll("[data-rm]").forEach(a=>a.onclick=()=>{ feeds.splice(+a.dataset.rm,1); drawFeeds(); }); }
function drawClaims(){ const q=$("csearch").value.toLowerCase(); const rows=claims.filter(c=>!q||(c[1]+c[2]).toLowerCase().includes(q));
  $("clist").innerHTML = rows.length ? rows.map(c=>`<div class="row2"><div class="body"><div class="k">${esc(c[0])} · 2026-11-29</div><div class="t">${esc(c[1])}</div>${c[2]?`<div class="d">${esc(c[2])}</div>`:""}<div class="u">${esc(c[3])}</div></div><div class="acts"><a>Delete</a></div></div>`).join("")
    : `<div class="row2"><div class="d">Nothing matches.</div></div>`; }
$("madd").onclick = () => { const t=$("mtext").value.trim(); if(!t) return; mem.unshift([$("mtype").value,t]); $("mtext").value=""; drawMem(); };
$("fadd").onclick = () => { const u=$("furl").value.trim(); if(!/^https?:\/\//.test(u)){ toast("Enter a web address starting with http:// or https://"); return; } feeds.push([new URL(u).hostname,u]); $("furl").value=""; drawFeeds(); };
$("fetch").onclick = () => toast("Fetching your feeds…");
$("csearch").oninput = drawClaims;
drawMem(); drawFeeds(); drawClaims();
// In-page jumps scroll instead of changing the route
root.querySelectorAll("[data-jump]").forEach(a => a.onclick = () => $(a.dataset.jump).scrollIntoView({ behavior: "smooth" }));
} });
})();
