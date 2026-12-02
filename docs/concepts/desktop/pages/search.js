(() => {
const css = `
.pg-search .modal { width:min(640px, 94vw); margin-top:min(100px, 8vh); overflow:hidden; }
.pg-search .q { display:flex; align-items:center; gap:12px; padding:14px 18px; border-bottom:1px solid var(--line); }
.pg-search .q input { flex:1; border:0; outline:0; background:transparent; font-size:15px; }
.pg-search .tabs { border:0; padding:6px 12px 0; }
.pg-search .res { padding:4px 8px 10px; max-height:60vh; overflow:auto; }
.pg-search .hit { display:flex; gap:12px; align-items:flex-start; padding:8px 10px; border-radius:8px; cursor:pointer; }
.pg-search .hit:hover { background:var(--field); }
.pg-search .hit svg.i { margin-top:3px; color:var(--muted); }
.pg-search .hit .b { flex:1; min-width:0; } .pg-search .hit .d { color:var(--muted); font-size:12px; white-space:nowrap; overflow:hidden; text-overflow:ellipsis; }
.pg-search .hit mark { background:none; color:var(--text); font-weight:600; }
.pg-search .hit small { color:var(--muted); font-size:12px; white-space:nowrap; }
.pg-search .arch { display:flex; gap:8px; align-items:center; color:var(--muted); font-size:12.5px; padding:8px 10px 2px; cursor:pointer; }
.pg-search .none { color:var(--muted); padding:10px; font-size:13px; }
`;
// [kind, title, snippet, when, archived]
const items = [["code", "Add the 7-day forecast chart", "Add a 7-day forecast chart to the weather dashboard, under today's card.", "Today"],
  ["chat", "Picking a weather API", "Which free weather API should I use for a small dashboard? Compare a few.", "Today"],
  ["chat", "Regex for ISO dates", "A regex that matches 2026-11-29 but not 2026-13-40.", "Yesterday"],
  ["chat", "Sourdough timing", "If I feed the starter at 9pm, when should I mix the dough?", "Mon"],
  ["code", "Dashboard layout sketch", "Lay out the weather dashboard as three cards.", "Oct 12", true]];
const esc = s => s.replace(/[&<>"]/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c]));

registerPage({ id: "search", title: "Search", nav: "Search", overlay: true, css,
  render(root, ctx) {
    root.innerHTML = `<div class="modal">
      <div class="q">${icon("search")}<input id="sq" value="dashboard" placeholder="Search chats and code…"><button class="iconbtn" id="sx" title="Close (Esc)">${icon("close")}</button></div>
      <div class="tabs" id="st"><button class="on" data-k="">All</button><button data-k="chat">Chat</button><button data-k="code">Code</button></div>
      <div class="res" id="sr"></div></div>`;
    const $ = id => root.querySelector("#" + id);
    let kind = "", archived = false;
    const draw = () => {
      const q = $("sq").value.trim().toLowerCase();
      const mark = s => { const e = esc(s); if (!q) return e; const i = e.toLowerCase().indexOf(esc(q)); return i < 0 ? e : e.slice(0, i) + "<mark>" + e.slice(i, i + esc(q).length) + "</mark>" + e.slice(i + esc(q).length); };
      const rows = items.filter(([k, t, s, w, a]) => (!kind || k === kind) && (archived || !a) && (!q || (t + " " + s).toLowerCase().includes(q)));
      $("sr").innerHTML = (rows.map(([k, t, s, w, a]) => `<div class="hit" data-go="${k}">${icon(k === "code" ? "braces" : "chat")}<div class="b"><div>${mark(t)}${a ? ' <span class="tag">ARCHIVED</span>' : ""}</div><div class="d">${mark(s)}</div></div><small>${w}</small></div>`).join("")
        || `<div class="none">Nothing matches.</div>`) + `<div class="arch" id="sa">${icon("archive")}${archived ? "Hide archived" : "Show archived"}</div>`;
    };
    $("sq").oninput = draw;
    $("st").onclick = e => { const b = e.target.closest("button"); if (!b) return; kind = b.dataset.k; $("st").querySelectorAll("button").forEach(x => x.classList.toggle("on", x === b)); draw(); };
    $("sr").onclick = e => { if (e.target.closest("#sa")) { archived = !archived; draw(); return; } const h = e.target.closest("[data-go]"); if (h) ctx.go(h.dataset.go); };
    $("sx").onclick = ctx.back;
    draw(); setTimeout(() => $("sq").focus(), 0);
  } });
})();
