/* Agent Orchestrator desktop concept: the window shell and the page API.

   Add a page: create pages/<id>.js and add <id> to PAGES below. The file calls

     registerPage({
       id: "model-hub",            // the #hash route
       title: "Model Hub",         // shown in the top bar
       nav: "Model Hub",           // sidebar label to highlight, or null
       css: ".pg-model-hub .x{}",  // optional, injected once; scope rules under .pg-<id>
       status: "…",                // optional, left text of the status bar
       overlay: false,             // optional: true renders as a modal over the current page
       render(root, ctx) { … }     // fill root (a fresh <div class="pg pg-<id>">) on every visit;
     });                           // may return a cleanup function, called when the page is left

   ctx: toast(msg), go(id), back() (closes an overlay), setTheme(name).
   Globals for pages: registerPage, icon(name) -> inline SVG string, ICONS.
   Wrap each page file in (() => { … })() so its names don't clash with other pages. */
const PAGES = ["chat", "code", "search", "tts", "mk", "settings",
  "model-hub", "model-settings", "remote-api", "images", "skills", "learning"];

const ICONS = {
  new: '<path d="M8 3v10M3 8h10"/>',
  search: '<circle cx="7" cy="7" r="4.5"/><path d="M10.5 10.5 14 14"/>',
  hub: '<path d="M8 2v9M4.5 7.5 8 11l3.5-3.5M3 14h10"/>',
  sliders: '<path d="M2 5h12M2 11h12"/><circle cx="6" cy="5" r="1.6"/><circle cx="10" cy="11" r="1.6"/>',
  cloud: '<path d="M4 11a3 3 0 0 1 .5-6 4 4 0 0 1 7.5 1.5A2.5 2.5 0 0 1 11.5 11z"/>',
  image: '<rect x="2.5" y="3" width="11" height="10" rx="1.5"/><circle cx="6" cy="6.5" r="1"/><path d="m3 12 3.5-3.5 2.5 2.5 1.5-1.5 2.5 2.5"/>',
  speaker: '<path d="M3 6v4h2.5L9 13V3L5.5 6z"/><path d="M11.5 5.5a3.5 3.5 0 0 1 0 5"/>',
  skills: '<path d="M3 2v12M6.5 2v12M10 2.5l3 11.5"/>',
  learn: '<path d="M2 6.5 8 3.5l6 3-6 3z"/><path d="M4.5 7.8v3.2c1 1 2.2 1.5 3.5 1.5s2.5-.5 3.5-1.5V7.8"/>',
  memory: '<circle cx="8" cy="8" r="5.5"/><path d="M8 5v3l2 1.5"/>',
  terminal: '<path d="m3 4.5 3 3-3 3M8 11.5h5"/>',
  edit: '<path d="M10.5 2.5l3 3L6 13H3v-3z"/>',
  globe: '<circle cx="8" cy="8" r="5.5"/><path d="M2.5 8h11M8 2.5c-2 2.5-2 8.5 0 11M8 2.5c2 2.5 2 8.5 0 11"/>',
  gear: '<circle cx="8" cy="8" r="2"/><path d="M8 1.8v1.7M8 12.5v1.7M1.8 8h1.7M12.5 8h1.7M3.6 3.6l1.2 1.2M11.2 11.2l1.2 1.2M3.6 12.4l1.2-1.2M11.2 4.8l1.2-1.2"/>',
  download: '<path d="M8 2.5v8M4.5 7 8 10.5 11.5 7M3 13.5h10"/>',
  folderplus: '<path d="M2 4.5h4l1.5 1.5H14V13H2z"/><path d="M8 8v3M6.5 9.5h3"/>',
  folder: '<path d="M2 4.5h4l1.5 1.5H14V13H2z"/>',
  chat: '<path d="M3 3.5h10v7H7l-3 2.5v-2.5H3z"/>',
  braces: '<path d="M6 2.5c-1.5 0-2 .5-2 2v1.5c0 1-.5 1.5-1.5 2 1 .5 1.5 1 1.5 2v1.5c0 1.5.5 2 2 2M10 2.5c1.5 0 2 .5 2 2v1.5c0 1 .5 1.5 1.5 2-1 .5-1.5 1-1.5 2v1.5c0 1.5-.5 2-2 2"/>',
  eye: '<path d="M1.5 8S4 3.5 8 3.5 14.5 8 14.5 8 12 12.5 8 12.5 1.5 8 1.5 8z"/><circle cx="8" cy="8" r="2"/>',
  mic: '<rect x="6" y="2" width="4" height="7.5" rx="2"/><path d="M3.5 8a4.5 4.5 0 0 0 9 0M8 12.5V14"/>',
  plus: '<path d="M8 3v10M3 8h10"/>',
  copy: '<rect x="5.5" y="5.5" width="8" height="8" rx="1.5"/><path d="M10.5 3.5V3a.5.5 0 0 0-.5-.5H3a.5.5 0 0 0-.5.5v7c0 .3.2.5.5.5h.5"/>',
  check: '<path d="m3 8.5 3 3 7-7"/>',
  close: '<path d="m4 4 8 8M12 4l-8 8"/>',
  lock: '<rect x="3.5" y="7" width="9" height="6.5" rx="1.5"/><path d="M5.5 7V5a2.5 2.5 0 0 1 5 0v2"/>',
  arrow: '<path d="M3 8h10M9.5 4.5 13 8l-3.5 3.5"/>',
  archive: '<rect x="2.5" y="3" width="11" height="3" rx=".5"/><path d="M3.5 6v7h9V6M6.5 8.5h3"/>',
  monitor: '<rect x="2" y="3" width="12" height="8" rx="1"/><path d="M6 14h4M8 11v3"/>',
  palette: '<path d="M8 2a6 6 0 1 0 0 12c1 0 1.3-.8.8-1.6-.6-.9 0-1.9 1-1.9H12a2 2 0 0 0 2-2A6 6 0 0 0 8 2z"/><circle cx="5" cy="7" r=".8"/><circle cx="8" cy="5" r=".8"/><circle cx="11" cy="7" r=".8"/>',
  layers: '<path d="m8 2.5 6 3-6 3-6-3z"/><path d="m2 8.5 6 3 6-3"/>',
  link: '<path d="M7 9a2.5 2.5 0 0 0 3.5 0l2-2A2.5 2.5 0 0 0 9 3.5l-.7.7M9 7a2.5 2.5 0 0 0-3.5 0l-2 2A2.5 2.5 0 0 0 7 12.5l.7-.7"/>',
  keyboard: '<rect x="1.5" y="4" width="13" height="8" rx="1.5"/><path d="M4 7h1M7 7h1M10 7h1M5 9.5h6"/>',
  puzzle: '<path d="M3 5h3a1.5 1.5 0 1 1 3 0h3v3a1.5 1.5 0 1 1 0 3v2H9a1.5 1.5 0 1 0-3 0H3v-3a1.5 1.5 0 1 0 0-3z"/>',
};
const icon = name => `<svg class="i" viewBox="0 0 16 16">${ICONS[name] || ""}</svg>`;

// Sidebar: [label, page id, icon]; a plain string is a group heading
const NAV = [["New", "chat", "new"], ["Search", "search", "search"],
  "Model Control", ["Model Hub", "model-hub", "hub"], ["Model Settings", "model-settings", "sliders"], ["Remote API", "remote-api", "cloud"],
  "Creator Suite", ["Images", "images", "image"], ["Text to Speech", "tts", "speaker", "NEW"],
  "Intelligence Lab", ["Skills", "skills", "skills"], ["Learning", "learning", "learn"], ["Memory & Knowledge", "mk", "memory"]];
const RECENTS = { CHAT: [["Picking a weather API", "chat"], ["Regex for ISO dates", "chat"], ["Sourdough timing", "chat"]],
  CODE: [["Add the 7-day forecast ch...", "code"]] };
const THEMES = [["Graphite", "#C0C0C0"], ["ParchmentDark", "#D97757"], ["Parchment", "#ebe5dc"], ["Oled", "#9B6BFF"], ["Gold", "#D4A017"], ["Glass", "#6EA8FF"]];
const DEFAULT_STATUS = "◎ C:\\Projects\\weather-app";

const pages = {};
function registerPage(p) {
  pages[p.id] = p;
  if (p.css) document.head.insertAdjacentHTML("beforeend", `<style data-page="${p.id}">${p.css}</style>`);
}

const $ = id => document.getElementById(id);
const esc = s => String(s).replace(/[&<>"]/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c]));
const labelOf = id => (NAV.find(n => Array.isArray(n) && n[1] === id && n[0] !== "New") || [])[0];

// Chrome
$("sh-side").innerHTML = `<div class="back">‹</div>` + NAV.map(n => typeof n === "string" ? `<div class="grp">${n}</div>` :
  `<div class="nav" data-go="${n[1]}"${n[0] === "New" ? ' data-new="1"' : ""}>${icon(n[2])}${esc(n[0])}${n[3] ? `<span class="new">${n[3]}</span>` : ""}</div>`).join("")
  + Object.entries(RECENTS).map(([sec, rows]) => `<div class="sec">${sec}<span class="acts">${icon("folderplus")}${icon("plus")}</span><small>RECENTS</small></div>`
    + rows.map(([t, id]) => `<div class="recent" data-go="${id}">${esc(t)}</div>`).join("")).join("")
  + `<div class="user"><div class="av">S</div><div>Sam<small>0 lifetime tokens</small></div><button class="iconbtn gear" data-go="settings" title="Settings">${icon("gear")}</button></div>`;
$("sh-load").innerHTML = `${icon("download")}<span>Load models ▾</span>`;
$("sh-tools").innerHTML = [["terminal", "Terminal"], ["edit", "Edit"], ["globe", "Browser"]]
  .map(([i, t]) => `<button class="iconbtn" title="${t}" data-tool="${t}">${icon(i)}</button>`).join("");
$("sh-side").onclick = e => {
  const el = e.target.closest("[data-go]"); if (!el) return;
  if (el.dataset.new) toast("New chat");
  if (el.classList.contains("recent")) { document.querySelectorAll(".recent").forEach(r => r.classList.toggle("on", r === el)); }
  go(el.dataset.go); document.body.classList.remove("side-open");
};
$("sh-tools").onclick = e => { const b = e.target.closest("[data-tool]"); if (b) toast(`${b.dataset.tool} opens beside the conversation.`); };
$("sh-load").onclick = () => toast("Load models: pick the Lead, Implementer and Reviewer models to load.");
$("sh-menu").onclick = () => document.body.classList.toggle("side-open");
$("sh-scrim").onclick = () => document.body.classList.remove("side-open");

function setTheme(t) {
  document.body.dataset.theme = t;
  ["--accent", "--accent2", "--onaccent"].forEach(v => document.body.style.removeProperty(v));
  document.querySelectorAll(".swatch").forEach(s => s.classList.toggle("on", s.dataset.t === t));
  try { localStorage.setItem("ao-concept-theme", t); } catch (e) { }
}
THEMES.forEach(([t, c]) => {
  const b = document.createElement("button"); b.className = "swatch"; b.dataset.t = t; b.style.background = c;
  b.title = t.replace("ParchmentDark", "Dark Parchment"); b.onclick = () => setTheme(t); $("sh-themes").append(b);
});
let saved = null; try { saved = localStorage.getItem("ao-concept-theme"); } catch (e) { }
setTheme(THEMES.some(([t]) => t === saved) ? saved : "Graphite");

let tt;
function toast(m) { $("sh-toast").textContent = m; $("sh-toast").classList.add("show"); clearTimeout(tt); tt = setTimeout(() => $("sh-toast").classList.remove("show"), 2600); }
function go(id) { location.hash = id; }
function back() { location.hash = base || "chat"; }
const ctx = { toast, go, back, setTheme };

// Routing
let base = null, cleanup = null, ovCleanup = null;
function closeOverlay() { if (ovCleanup) ovCleanup(); ovCleanup = null; $("sh-overlay").hidden = true; $("sh-overlay").replaceChildren(); }
function mount(host, id) {
  const root = document.createElement("div"); root.className = `pg pg-${id}`; host.replaceChildren(root);
  const p = pages[id];
  if (p) return p.render(root, ctx) || null;
  root.innerHTML = `<div class="coming"><div><h1>${esc(labelOf(id) || id)}</h1><p class="sub">Concept coming.</p></div></div>`;
  return null;
}
function route() {
  const id = decodeURIComponent(location.hash.slice(1)) || "chat", p = pages[id];
  if (p && p.overlay) {
    if (!base) show("chat");
    closeOverlay(); $("sh-overlay").hidden = false; ovCleanup = mount($("sh-overlay"), id); return;
  }
  const wasOverlay = !$("sh-overlay").hidden; closeOverlay();
  if (wasOverlay && id === base) return; // closing an overlay keeps the page underneath as it was
  show(id);
}
function show(id) {
  if (cleanup) cleanup();
  base = id; const p = pages[id];
  $("sh-page").scrollTop = 0; cleanup = mount($("sh-page"), id);
  $("sh-title").textContent = p ? p.title : labelOf(id) || id;
  $("sh-status").textContent = (p && p.status) || DEFAULT_STATUS;
  const nav = p ? p.nav : labelOf(id);
  document.querySelectorAll(".nav").forEach(n => n.classList.toggle("on", !n.dataset.new && n.textContent.replace("NEW", "") === nav));
  if (!document.querySelector(".recent.on") || document.querySelector(".recent.on").dataset.go !== id)
    document.querySelectorAll(".recent").forEach(r => r.classList.toggle("on", r.dataset.go === id && r === document.querySelector(`.recent[data-go="${id}"]`)));
}
$("sh-overlay").onclick = e => { if (e.target === $("sh-overlay") || e.target.classList.contains("pg")) back(); };
document.addEventListener("keydown", e => { if (e.key === "Escape" && !$("sh-overlay").hidden) back(); });
window.addEventListener("hashchange", route);

// Load every page file, then route; a missing file just stays unregistered
Promise.all(PAGES.map(id => new Promise(done => {
  const s = document.createElement("script"); s.src = `pages/${id}.js`; s.onload = s.onerror = done; document.body.append(s);
}))).then(route);
