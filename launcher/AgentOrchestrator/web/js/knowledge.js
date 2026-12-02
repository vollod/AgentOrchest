// The drawer's Knowledge: the PC's Memory & Knowledge > Knowledge (GET/POST /api/knowledge, the PC's knowledge.py and Fetch now):
// followed feeds with Remove, Add URL, Fetch now with the last fetch's line and errors, and the claims (newest first, or a search's
// best matches) with Delete and More. The search is the phone's own; changes show on the PC's page too.

// A claim's top line, as the PC's: "source · date" ("seen <date>" when the date is when it was fetched).
export function claimMeta(c) {
  const date = (c.published || '').length > 10 ? c.published.slice(0, 10) : c.published || '';
  return `${c.source || ''} · ${c.date_source === 'fetched' ? 'seen ' : ''}${date}`;
}
// A claim's text without its title: the engine stores "title: summary".
export function claimRest(c) {
  const title = c.title || '', text = c.text || '';
  return title && text.startsWith(title + ': ') ? text.slice(title.length + 2) : text === title ? '' : text;
}
// Feed text is untrusted: only an http(s) link opens.
export function safeLink(url) {
  try { const u = new URL(url); return u.protocol === 'http:' || u.protocol === 'https:' ? u.href : null; } catch { return null; }
}
export const claimsHead = q => q ? `CLAIMS MATCHING "${q.toUpperCase()}"` : 'CLAIMS, NEWEST FIRST';

if (typeof document !== 'undefined') {
  const { api } = await import('./api.js');
  const { h } = await import('./h.js');
  const { registerScreen, fail, toast } = await import('./main.js');
  const $ = s => document.getElementById(s);
  const view = $('view-knowledge');
  let query = '', claims = [], feedCount = 0, timer = null;

  const post = async body => {
    try { return await api.post('/api/knowledge', body); } catch (err) { fail(err); return null; }
  };

  function feedRow(f) {
    return h('div', { class: 'rowline krow' },
      h('div', { class: 'item-text' }, h('b', {}, f.title || f.url), f.title && h('small', {}, f.url)),
      h('button', { class: 'btn ghost', onclick: async () => { const r = await post({ action: 'remove-feed', url: f.url }); if (r) load(); } }, 'Remove'));
  }
  function claimRow(c) {
    const link = safeLink(c.link), rest = claimRest(c);
    return h('div', { class: 'rowline krow kclaim' },
      h('div', {}, h('small', { class: 'kmeta' }, claimMeta(c)), c.title && h('b', {}, c.title), rest && h('p', { class: 'muted' }, rest),
        link && h('a', { class: 'klink', href: link, target: '_blank', rel: 'noopener noreferrer' }, link)),
      h('button', { class: 'btn ghost', onclick: async () => {
        const r = await post({ action: 'delete-claim', id: c.id });
        if (r?.deleted) { claims = claims.filter(x => x.id !== c.id); drawClaims(); }
      } }, 'Delete'));
  }

  function drawFeeds(feeds) {
    if (!feeds) return;
    feedCount = feeds.length;
    $('kfeeds').replaceChildren(...(feeds.length ? feeds.map(feedRow) : [h('p', { class: 'muted' }, 'Nothing followed yet. Add a feed or web page address below.')]));
  }
  function drawClaims(more = false) {
    $('kclaimshead').textContent = claimsHead(query);
    $('kclaims').replaceChildren(...(claims.length ? claims.map(claimRow) : [h('p', { class: 'muted' }, query ? 'No claims match.' : 'No claims yet. Follow a feed and press Fetch now.')]));
    $('kmore').hidden = !more;
  }
  function drawFetch(r) {
    const fetch = $('kfetch');
    fetch.textContent = r.fetching ? 'Fetching…' : 'Fetch now';
    fetch.disabled = r.fetching || feedCount === 0;
    $('kdigest').hidden = !r.digest;
    $('kdigest').textContent = r.digest || '';
    $('kdigesterrors').replaceChildren(...(r.digestErrors || []).map(e => h('p', { class: 'hintline danger tight' }, e)));
    clearTimeout(timer);
    timer = r.fetching ? setTimeout(() => { if (view.classList.contains('on')) load(); }, 3000) : null; // asks again until the fetch ends
  }

  async function load(offset = 0) {
    let r;
    try { r = await api.get(`/api/knowledge?offset=${offset}` + (query ? '&q=' + encodeURIComponent(query) : '')); } catch (err) { fail(err); return; }
    $('kerror').hidden = !r.error;
    $('kerror').textContent = r.error || '';
    drawFeeds(r.feeds);
    claims = offset ? claims.concat(r.claims) : r.claims;
    drawClaims(r.more);
    drawFetch(r);
  }

  const add = async () => {
    const url = $('kurl').value.trim();
    if (!url) return;
    const r = await post({ action: 'add-feed', url });
    if (r) { $('kurl').value = ''; load(); }
  };
  $('kadd').addEventListener('click', add);
  $('kurl').addEventListener('keydown', e => { if (e.key === 'Enter') add(); });
  $('kfetch').addEventListener('click', async () => { if (await post({ action: 'fetch' })) { toast('Fetching the feeds on the PC'); load(); } });
  $('ksearch').addEventListener('keydown', e => { if (e.key === 'Enter') { query = e.target.value.trim(); e.target.blur(); load(); } });
  $('ksearch').addEventListener('search', e => { if (!e.target.value) { query = ''; load(); } }); // the field's clear button
  $('kmore').addEventListener('click', () => load(claims.length));
  registerScreen('knowledge', { show: () => load() });
}
