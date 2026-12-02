// System Monitoring (the drawer's System monitoring): the PC's own page as cards, from GET /api/system, which that PC fills with
// its own numbers and each online PC's (asked from there). Asked every 2 s while the page shows; each PC keeps 60 s of CPU and GPU.

export const HISTORY = 30; // samples per PC, 2 s apart: 60 s
const GB = 2 ** 30;

export const pillText = status => ({
  offline: 'offline or older version', outdated: 'update to see stats', denied: 'not your account', connecting: 'connecting…',
})[status] || '';

// A card's rows, as the PC's: CPU, RAM, then GPU, VRAM and Temp when reported (else "No NVIDIA GPU"); pct null = no bar.
export function meters(s) {
  const gb = n => (n / GB).toFixed(1);
  const list = [
    { label: 'CPU', pct: s.cpuPct ?? 0, text: s.cpuPct == null ? '…' : `${Math.round(s.cpuPct)}%` },
    { label: 'RAM', pct: s.ramTotal > 0 ? 100 * s.ramUsed / s.ramTotal : 0, text: `${gb(s.ramUsed)} / ${gb(s.ramTotal)} GB` },
  ];
  if (s.gpuPct != null) list.push({ label: 'GPU', pct: s.gpuPct, text: `${Math.round(s.gpuPct)}%` });
  if (s.vramUsed != null && s.vramTotal > 0) list.push({ label: 'VRAM', pct: 100 * s.vramUsed / s.vramTotal, text: `${gb(s.vramUsed)} / ${gb(s.vramTotal)} GB` });
  if (s.gpuTempC != null) list.push({ label: 'Temp', pct: null, text: `${Math.round(s.gpuTempC)} °C` });
  return list;
}
export const noGpu = s => s.gpuPct == null && s.vramUsed == null && s.vramTotal == null && s.gpuTempC == null;
export const modelText = s => s.model ? 'Model: ' + s.model : 'No model loaded';

// A round's sample into a PC's history (oldest first, at most HISTORY); none for a round without a CPU figure, as the PC's.
export function push(history, pc) {
  if (pc.status === 'ok' && pc.now?.cpuPct != null) {
    history.push({ cpu: pc.now.cpuPct, gpu: pc.now.gpuPct ?? null });
    if (history.length > HISTORY) history.shift();
  }
  return history;
}

// An SVG polyline's points: the samples right-aligned over HISTORY slots, 0-100 % bottom to top.
export function points(history, pick, w, h) {
  const first = HISTORY - history.length;
  return history.map((x, i) => [i, pick(x)]).filter(([, v]) => v != null)
    .map(([i, v]) => `${(w * (first + i) / (HISTORY - 1)).toFixed(1)},${(3 + (h - 6) * (1 - Math.min(100, Math.max(0, v)) / 100)).toFixed(1)}`).join(' ');
}

if (typeof document !== 'undefined') {
  const { api } = await import('./api.js');
  const { h } = await import('./h.js');
  const { registerScreen } = await import('./main.js');
  const view = document.getElementById('view-system'), grid = view.querySelector('.vbody');
  const histories = new Map();
  let timer = null;

  const spark = hist => {
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('class', 'spark');
    svg.setAttribute('viewBox', '0 0 300 44');
    svg.setAttribute('preserveAspectRatio', 'none');
    for (const [pick, cls] of [[x => x.cpu, 'cpu'], [x => x.gpu, 'gpu']]) {
      const line = document.createElementNS('http://www.w3.org/2000/svg', 'polyline');
      line.setAttribute('class', cls);
      line.setAttribute('points', points(hist, pick, 300, 44));
      svg.append(line);
    }
    return svg;
  };
  const meter = m => h('div', { class: 'meter' }, h('span', {}, m.label),
    m.pct == null ? h('span') : h('span', { class: 'track' }, h('span', { style: `width:${Math.min(100, Math.max(0, m.pct)).toFixed(1)}%` })),
    h('span', { class: 'mono' }, m.text));
  const card = pc => {
    const hist = histories.get(pc.key) || [];
    const pill = pillText(pc.status), s = pc.now;
    return h('div', { class: 'card pccard' },
      h('div', { class: 'pchead' }, h('b', {}, pc.name), pc.self && h('small', {}, 'this PC'), pill && h('span', { class: 'pill' }, pill)),
      s && [meters(s).map(meter), noGpu(s) && h('p', { class: 'muted' }, 'No NVIDIA GPU'),
        h('div', { class: 'pcmodel' }, h('span', {}, modelText(s)), s.busy && h('span', { class: 'chip on' }, 'Busy')),
        h('div', { class: 'pclegend' }, h('span', { class: 'cpu' }, 'CPU'), hist.some(x => x.gpu != null) && h('span', { class: 'gpu' }, 'GPU'), h('small', {}, '60 s')),
        spark(hist)]);
  };

  const shown = () => view.classList.contains('on') && !document.hidden;
  async function round() {
    timer = null;
    if (!shown()) return; // the page closed (or the app went to the background): no more asking
    try {
      const { pcs } = await api.get('/api/system');
      for (const key of [...histories.keys()]) if (!pcs.some(pc => pc.key === key)) histories.delete(key);
      for (const pc of pcs) histories.set(pc.key, push(histories.get(pc.key) || [], pc));
      if (shown()) grid.replaceChildren(...pcs.map(card));
    } catch { /* the next round tries again */ }
    if (shown()) timer = setTimeout(round, 2000);
  }
  const start = () => { if (!timer) round(); };
  registerScreen('system', { show: start });
  document.addEventListener('visibilitychange', () => { if (shown()) start(); });
}
