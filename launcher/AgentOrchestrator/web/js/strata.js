// The drawer's Start Strata button: the PC's sidebar button (/api/strata), which always starts Strata on the primary PC.
// "Start Strata" (a sheet with Vision and Projection, the PC's last choices) -> "Starting Strata… m:ss" -> "Stop Strata" (red);
// a tap while starting or running stops it.

export const label = (state, seconds = 0) =>
  state === 'starting' ? `Starting Strata… ${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')}`
  : state === 'running' ? 'Stop Strata' : 'Start Strata';

// How often to ask the PC while the drawer is open: every 2 s while starting, else every 10 s.
// The Context picker's sizes as the PC's window shows them: 131072 -> "128k".
export const contextText = size => `${size / 1024}k`;

export const pollEvery = state => state === 'starting' ? 2 : 10;

if (typeof document !== 'undefined') {
  const { api } = await import('./api.js');
  const { fail, toast, openSheet, closeOverlays, pinned } = await import('./main.js');
  const btn = document.getElementById('strata'), text = document.getElementById('stratatext');
  const vision = document.getElementById('stratavision'), projection = document.getElementById('strataprojection');
  const context = document.getElementById('stratacontext');
  let now = { state: 'off', seconds: 0 }, ticks = 0, timer = null, busy = false;

  const draw = () => {
    text.textContent = label(now.state, now.seconds);
    btn.setAttribute('aria-label', now.state === 'off' ? 'Start Strata on the primary PC' : 'Stop Strata');
    btn.querySelector('use').setAttribute('href', now.state === 'off' ? '#i-play' : '#i-stop');
    btn.classList.toggle('danger', now.state === 'running'); // running: the tap stops it, in red
  };
  const take = s => {
    now = { state: s.state, seconds: s.seconds || 0 };
    ticks = 0;
    draw();
    vision.classList.toggle('on', s.vision !== false);
    projection.classList.toggle('on', s.projection !== false);
    if (s.contexts?.length) // the PC's sizes, its saved one lit (main.js lights a tapped one and keeps data-value)
      context.replaceChildren(...s.contexts.map(size => {
        const b = document.createElement('button');
        b.textContent = contextText(size);
        b.dataset.segOn = String(size);
        b.classList.toggle('on', size === s.context);
        return b;
      }));
    context.dataset.value = String(s.context ?? '');
  };
  const look = async () => { try { take(await api.get('/api/strata')); } catch { /* the next look tries again */ } };
  const open = () => pinned.matches || document.getElementById('drawer').classList.contains('open'); // pinned: always shows

  // Each second while the drawer shows: the clock, and a look at the PC when it is due.
  const tick = () => {
    if (!open()) { clearInterval(timer); timer = null; return; }
    ticks++;
    if (now.state === 'starting') { now.seconds++; draw(); }
    if (!busy && ticks % pollEvery(now.state) === 0) look();
  };
  document.addEventListener('click', e => {
    if (!e.target.closest('[data-drawer]')) return;
    setTimeout(watch);
  });
  const watch = () => { if (open() && !timer) { look(); timer = setInterval(tick, 1000); } };
  pinned.addEventListener('change', watch);
  watch();

  const send = async body => {
    if (busy) return;
    busy = true;
    btn.disabled = true;
    try {
      take(await api.post('/api/strata', body));
      if (body.action === 'start') toast('Starting Strata on the primary PC');
    } catch (err) { fail(err); look(); }
    finally { busy = false; btn.disabled = false; }
  };
  btn.addEventListener('click', () => now.state === 'off' ? openSheet('sheet-strata') : send({ action: 'stop' }));
  for (const s of [vision, projection]) s.addEventListener('click', () => s.classList.toggle('on'));
  document.getElementById('stratago').addEventListener('click', () => {
    closeOverlays();
    const size = Number(context.dataset.value);
    send({ action: 'start', vision: vision.classList.contains('on'), projection: projection.classList.contains('on'), ...(size ? { context: size } : {}) });
  });
}
