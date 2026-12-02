// The Settings tab: the desktop's Settings (General, Appearance, Models, Agents, Plugins, About) from GET /api/settings; each control
// writes POST /api/settings {key, value} at once and draws the settings the PC answers with (a refusal redraws the last ones). The
// GET shape -> rows, the normalising and the accent -> tokens mapping are pure (Node tests them); the DOM part loads only in a page.
import { api } from './api.js';
import { h, icon } from './h.js';
import { t, tp, numLocale, getLang, setLang } from './i18n.js';

/* ---------- pure ---------- */
// The GET shape with every section and list present; followTabs 3..11 (0, missing or 11+ is Unlimited = 11, as the desktop's slider).
export function normalize(s = {}) {
  const g = s.general || {}, a = s.appearance || {}, m = s.models || {}, tabs = Number(g.followTabs);
  return {
    general: { ...g, linkOpen: g.linkOpen || '', followTabs: !tabs || tabs >= 11 ? 11 : Math.max(3, Math.round(tabs)),
      computerApps: g.computerApps || [], stats: g.stats || '', phoneApp: g.phoneApp || {} },
    appearance: { ...a, themes: a.themes || [], accents: a.accents || [] },
    models: { ...m, share: m.share || {} },
    agents: { ...s.agents, codeEngine: s.agents?.codeEngine || '' },
    plugins: { ponytail: s.plugins?.ponytail || '' },
    about: s.about || {},
  };
}

export const tabsText = n => n >= 11 ? t('set.gen.tabs_unlimited') : tp('set.gen.tabs', n);
// An approved application's name from its .exe path.
export const appName = path => String(path).split(/[\\/]/).pop();
export const currentAccent = s => s.appearance.accents.find(x => x.key === s.appearance.accent);

// The phone's accent tokens for a colour ("#RRGGBB", or WPF's "#AARRGGBB"): the colour, a lighter one (40% toward white) and the
// text on it (dark on a light accent, as the concept's swatches); null for anything else.
export function accentTokens(color) {
  const m = /^#?(?:[0-9a-f]{2})?([0-9a-f]{6})$/i.exec(color || '');
  if (!m) return null;
  const rgb = [0, 2, 4].map(i => parseInt(m[1].slice(i, i + 2), 16));
  const hex = cs => '#' + cs.map(c => c.toString(16).padStart(2, '0')).join('').toUpperCase();
  const lin = c => (c /= 255) <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
  const lum = 0.2126 * lin(rgb[0]) + 0.7152 * lin(rgb[1]) + 0.0722 * lin(rgb[2]);
  return { '--accent': hex(rgb), '--accent-light': hex(rgb.map(c => Math.round(c + (255 - c) * 0.4))),
    '--on-accent': lum > 0.3 ? '#141414' : '#FFFFFF' };
}

// The Usage page's bars from GET /api/usage's `days` ([{day: "yyyy-MM-dd", tokens}], oldest first): each one's height in percent of
// the busiest day (0 when every day is 0), its weekday letter and its tokens.
export function usageBars(days = []) {
  const max = Math.max(0, ...days.map(d => d.tokens || 0));
  const weekdays = t('usage.weekdays');
  return days.map(({ day, tokens = 0 }) => {
    const [y, m, d] = String(day).split('-').map(Number);
    return { letter: weekdays[new Date(y, m - 1, d).getDay()] || '', h: max ? Math.round(tokens / max * 100) : 0, tokens };
  });
}
// A task's length in seconds as "1 h 05 min", "12 min 30 s" or "45 s".
export function duration(sec) {
  const t0 = Math.max(0, Math.round(sec || 0)), hh = Math.floor(t0 / 3600), mm = Math.floor(t0 % 3600 / 60), ss = t0 % 60;
  return hh ? t('dur.hm', hh, String(mm).padStart(2, '0')) : mm ? t('dur.ms', mm, ss) : t('dur.s', ss);
}

// The phone asks before these go on (the desktop's own switches do not ask; the phone is a step further from the PC).
export const confirmFor = (key, value) => {
  if (value !== true) return null;
  if (key === 'fullAccess') return { title: t('set.ag.confirm_full_title'), yes: t('set.ag.confirm_full_yes'), text: t('set.ag.confirm_full_text') };
  if (key === 'resetStats') return { title: t('usage.reset_confirm_title'), yes: t('usage.reset_confirm_yes'), text: t('usage.reset_confirm_text') };
  return null;
};

// A page's rows, top to bottom: {type: head | note | info | switch | seg | radio | slider | accents | button, ...}. Writable rows carry
// the POST key and the current value; seg and radio options are [value, label, hint?].
export function rows(page, s) {
  const { general: g, appearance: a, models: m, agents: ag, plugins: p, about } = s;
  const head = text => ({ type: 'head', text }), note = text => ({ type: 'note', text });
  const sw = (key, value, label, hint) => ({ type: 'switch', key, value: !!value, label, hint });
  const seg = (key, value, label, options, wide = false) => ({ type: 'seg', key, value, label, options, wide });
  const radio = (key, value, options) => ({ type: 'radio', key, value, options });
  const info = (label, text, hint) => ({ type: 'info', label, text, hint });
  switch (page) {
    case 'general': return [
      ...(g.languages?.length ? [head(t('set.gen.language')), seg('language', g.language || getLang(), t('set.gen.language_label'), g.languages.map(l => [l.code, l.name]), true)] : []),
      head(t('set.gen.startup')), sw('startWithWindows', g.startWithWindows, t('set.gen.startup_windows'), t('set.gen.startup_hint')),
      head(t('set.gen.notifications')), sw('notifyWhenDone', g.notifyWhenDone, t('set.gen.notify_done'), t('set.gen.notify_hint')),
      head(t('set.gen.links')), seg('linkOpen', g.linkOpen, t('set.gen.open_links'), [['', t('set.gen.link_ask')], ['app', t('set.gen.link_app')], ['default', t('set.gen.link_default')]], true),
      { type: 'slider', key: 'followTabs', value: g.followTabs, min: 3, max: 11, label: t('set.gen.follow_tabs') },
      head(t('set.gen.computer')), sw('computerUse', g.computerUse, t('set.gen.computer_label'), t('set.gen.computer_hint')),
      info(t('set.gen.approved_apps'), g.computerApps.length ? g.computerApps.map(appName).join(', ') : t('set.gen.none_approved'), t('set.gen.approved_hint')),
      head(t('set.gen.usage_stats')), { type: 'nav', open: 'view-usage', label: t('set.gen.usage_tokens'), text: g.stats || '—' },
      head(t('set.gen.phone_app')), info(t('set.gen.phone_tailscale'), g.phoneApp.on ? t('common.on') + (g.phoneApp.address ? ' · ' + g.phoneApp.address : '') : t('common.off'),
        t('set.gen.phone_hint'))];
    case 'appearance': return [
      head(t('set.app.theme')), radio('theme', a.theme, a.themes.map(th => [th.key, th.name])),
      head(t('set.app.accent', currentAccent(s)?.name || a.accent || '')), { type: 'accents', key: 'accent', value: a.accent, options: a.accents },
      note(t('set.app.accent_note')),
      head(t('set.app.conversation')), sw('centerChat', a.centerChat, t('set.app.center'), t('set.app.center_hint')),
      seg('readingSize', a.readingSize, t('set.app.reading'), [['compact', t('set.app.reading_compact')], ['comfortable', t('set.app.reading_comfortable')], ['large', t('set.app.reading_large')]], true),
      seg('emoji', a.emoji, t('set.app.emoji'), [['none', t('set.app.emoji_none')], ['less', t('set.app.emoji_less')], ['standard', t('set.app.emoji_standard')], ['more', t('set.app.emoji_more')]], true),
      sw('contextPercent', a.contextPercent, t('set.app.ctx_pct')),
      sw('suggestNext', a.suggestNext, t('set.app.suggest'), t('set.app.suggest_hint'))];
    case 'models': return [
      head(t('set.mod.loading')), sw('keepLoaded', m.keepLoaded, t('set.mod.keep_loaded'), t('set.mod.keep_loaded_hint')),
      head(t('set.mod.several')), radio('multiModel', m.multiModel, [['never', t('set.mod.never'), t('set.mod.never_hint')],
        ['fit', t('set.mod.fit'), t('set.mod.fit_hint')], ['always', t('set.mod.always'), t('set.mod.always_hint')]]),
      head(t('set.mod.share_head')), sw('share.on', m.share.on, t('set.mod.share_label'), t('set.mod.share_hint')),
      note(t('set.mod.note'))];
    case 'agents': return [
      head(t('set.ag.workflow')), radio('workflow', ag.workflow, [['dual', t('set.ag.wf_dual'), t('set.ag.wf_dual_hint')],
        ['tri', t('set.ag.wf_tri'), t('set.ag.wf_tri_hint')], ['solo', t('set.ag.wf_solo'), t('set.ag.wf_solo_hint')]]),
      head(t('set.ag.code_engine')), radio('codeEngine', ag.codeEngine, [['', t('set.ag.builtin'), t('set.ag.builtin_hint')], ['pi', t('set.ag.pi'), t('set.ag.pi_hint')]]),
      head(t('set.ag.sandbox')),
      sw('fullAccess', ag.fullAccess, t('set.ag.full_access'), t('set.ag.full_access_hint')),
      sw('sandboxNetwork', ag.sandboxNetwork, t('set.ag.net')),
      note(t('set.ag.note'))];
    case 'plugins': return [
      head(t('set.plug.ponytail')), seg('ponytail', p.ponytail, '', [['', t('common.off')], ['lite', t('set.plug.lite')], ['full', t('set.plug.full')], ['ultra', t('set.plug.ultra')]], true),
      note(t('set.plug.note'))];
    case 'about': return [info(t('set.about.version'), about.version || '—'), info(t('set.about.pc'), about.pc || '—')];
    default: return [];
  }
}

/* ---------- the screen ---------- */
if (typeof document !== 'undefined') {
  const { registerScreen, fail, toast, confirmSheet } = await import('./main.js');
  const $ = s => document.querySelector(s);
  const PAGES = ['general', 'appearance', 'models', 'agents', 'plugins', 'about'];
  let state = null, page = 'settings', lastUsage = null;

  // The accent of the PC's current theme on the phone's own tokens (on every GET and write).
  const applyAccent = () => {
    const tokens = accentTokens(currentAccent(state)?.color);
    for (const [k, v] of Object.entries(tokens || {})) document.documentElement.style.setProperty(k, v);
  };
  const take = s => {
    state = normalize(s);
    if (state.general?.language) setLang(state.general.language);
    applyAccent();
    draw();
  };
  const load = () => api.get('/api/settings').then(take, fail);

  // A write; the PC's answer is drawn (it may normalise), a refusal (400/409: its message) redraws the settings from before.
  async function write(key, value) {
    let r;
    try { r = await api.post('/api/settings', { key, value }); } catch (err) { fail(err); draw(); return; }
    take(r.settings);
  }
  function change(key, value) {
    const ask = confirmFor(key, value);
    if (ask) confirmSheet(ask.title, ask.text, () => write(key, value), ask.yes);
    else write(key, value);
  }
  function resetStats() {
    const ask = confirmFor('resetStats', true);
    confirmSheet(ask.title, ask.text, async () => {
      try { await api.post('/api/settings/reset-stats'); } catch (err) { fail(err); return; }
      toast(t('usage.reset_toast'));
      load();
      if (page === 'usage') loadUsage();
    }, ask.yes);
  }

  const label = r => h('div', {}, r.label && h('b', {}, r.label), r.text != null && h('small', {}, r.text), r.hint && h('small', {}, r.hint));
  function row(r) {
    switch (r.type) {
      case 'head': return h('p', { class: 'secthead' }, r.text);
      case 'note': return h('p', { class: 'hintline' }, r.text);
      case 'info': return h('div', { class: 'rowline' }, label(r));
      case 'nav': return h('button', { class: 'navrow flat', 'data-open': r.open }, h('span', { class: 'item-text' }, h('b', {}, r.label), h('small', {}, r.text)),
        icon('chevron', 'ic sm chev'));
      case 'switch': return h('div', { class: 'rowline' }, label(r), h('button', {
        class: 'switch' + (r.value ? ' on' : ''), 'aria-label': r.label, 'aria-pressed': String(r.value),
        onclick: e => { if (!confirmFor(r.key, !r.value)) e.currentTarget.classList.toggle('on'); change(r.key, !r.value); } }));
      case 'seg': { // main.js lights the tapped button
        const bar = h('div', { class: 'seg ' + (r.wide ? 'wide' : 'small') },
          r.options.map(([v, text]) => h('button', { class: v === r.value ? 'on' : null, onclick: () => change(r.key, v) }, text)));
        return r.wide ? [r.label && h('div', { class: 'rowline' }, label(r)), bar] : h('div', { class: 'rowline' }, label(r), bar);
      }
      case 'radio': return h('div', { class: 'list', 'data-radio-group': true }, r.options.map(([v, text, hint]) =>
        h('button', { class: 'radiorow' + (v === r.value ? ' on' : ''), 'data-radio': true, onclick: () => { if (v !== r.value) change(r.key, v); } },
          h('span', { class: 'item-text' }, h('b', {}, text), hint && h('small', {}, hint)), h('span', { class: 'tick' }))));
      case 'slider': {
        const pill = h('span', { class: 'pill' }, tabsText(r.value));
        const input = h('input', { class: 'slider', type: 'range', min: r.min, max: r.max, step: 1, value: r.value, 'aria-label': r.label,
          oninput: e => { pill.textContent = tabsText(+e.target.value); }, onchange: e => change(r.key, +e.target.value) });
        return [h('div', { class: 'rowline' }, label(r), pill), input];
      }
      case 'accents': return h('div', { class: 'accents' }, r.options.map(o => {
        const b = h('button', { class: 'acc' + (o.key === r.value ? ' on' : ''), 'aria-label': o.name, onclick: () => change(r.key, o.key) });
        b.style.setProperty('--a', o.color);
        return b;
      }));
    }
  }

  function draw() {
    if (!state) return;
    const { version, pc } = state.about;
    const verText = version ? (/^(version|версия) /i.test(version) ? version : t('set.about.version_n', version)) : '';
    $('#setabout').textContent = [verText, pc].filter(Boolean).join(' · ') || t('set.about_default');
    $('#aboutver').textContent = verText;
    if (!PAGES.includes(page)) return;
    const view = $('#view-' + page);
    (view.querySelector('[data-rows]') || view.querySelector('.vbody')).replaceChildren(...rows(page, state).map(row).flat().filter(Boolean));
  }

  // The Usage page (GET /api/usage): lifetime (all PCs, this one's beneath), the last 7 days, the longest task, per PC, Reset.
  const fmt = n => (n || 0).toLocaleString(numLocale());
  function drawUsage(u) {
    lastUsage = u;
    const bars = usageBars(u.days);
    $('#view-usage .vbody').replaceChildren(
      h('div', { class: 'card stat' }, h('p', { class: 'secthead inline' }, t('usage.lifetime')), h('p', { class: 'bignum' }, fmt(u.combined ?? u.lifetime)),
        h('p', { class: 'muted' }, t('usage.all_pcs', fmt(u.lifetime)))),
      h('p', { class: 'secthead' }, t('usage.last_7')),
      h('div', { class: 'bars' }, bars.map(b => { const el = h('span', { title: t('usage.tokens_tip', fmt(b.tokens)) }); el.style.setProperty('--h', b.h + '%'); return el; })),
      h('div', { class: 'barlabels' }, bars.map(b => h('span', {}, b.letter))),
      h('div', { class: 'list' }, h('div', { class: 'rowline' }, h('div', {}, h('b', {}, t('usage.longest'))), h('span', { class: 'pill' }, duration(u.longestTask)))),
      (u.pcs || []).length > 0 && h('p', { class: 'secthead' }, t('usage.by_pc')),
      h('div', { class: 'list' }, (u.pcs || []).map(pc => h('div', { class: 'rowline' }, h('div', {}, h('b', {}, pc.name)), h('span', { class: 'pill' }, fmt(pc.lifetime))))),
      h('div', { class: 'pad' }, h('button', { class: 'btn ghost', onclick: resetStats }, t('usage.reset'))));
  }
  const loadUsage = () => api.get('/api/usage').then(drawUsage, fail);
  registerScreen('usage', { show() { page = 'usage'; loadUsage(); } });

  for (const name of ['settings', ...PAGES])
    registerScreen(name, { show() {
      page = name; draw(); load();
      if (name === 'agents') document.dispatchEvent(new Event('ao:agents')); // agents.js: the workers under the global rows
    } });

  document.addEventListener('ao:lang', () => {
    draw();
    if (page === 'usage' && lastUsage) drawUsage(lastUsage);
  });

  // Connected (main.js): the PC's accent from the start, before Settings is opened; a PC without the route keeps the default.
  document.addEventListener('ao:hello', () => api.get('/api/settings').then(take, () => {}));
}
