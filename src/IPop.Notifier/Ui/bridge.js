// Talks to the app (C#) over WebView2 messages. The page never holds the iPop token: the app calls an
// allow-listed set of iPop routes for it (Core/ApiBridge.cs).
(function () {
  const wv = window.chrome && window.chrome.webview;
  const waits = new Map();
  let seq = 0;
  const handlers = {};
  const post = m => wv && wv.postMessage(m);

  if (wv) wv.addEventListener('message', e => {
    const m = e.data || {};
    if ((m.type === 'apiResult' || m.type === 'imageResult') && waits.has(m.id)) {
      const w = waits.get(m.id); waits.delete(m.id); w(m); return;
    }
    if (m.type === 'theme') {
      const h = document.documentElement;
      h.classList.toggle('dark', !!m.dark); h.classList.toggle('large', !!m.large);
      // Settings › Appearance › Animations "Reduced" (1.5.1). Never prefers-reduced-motion: Windows "Animation
      // effects" is off on many office PCs and must not take the Notifier's motion with it.
      h.classList.toggle('reduce-motion', !!m.reduceMotion);
      if (m.mode) h.dataset.theme = m.mode;
    }
    if (m.type === 'winstate') winState(m);
    if (m.type === 'toast') snack(m.text);
    (handlers[m.type] || []).forEach(h => h(m));
  });

  function call(type, extra) {
    return new Promise(res => { const id = ++seq; waits.set(id, res); post(Object.assign({ type, id }, extra)); });
  }
  async function api(method, path, body) {
    const r = await call('api', { method, path, body });
    return { ok: r.status >= 200 && r.status < 300, status: r.status, json: r.json };
  }
  const imgCache = new Map();
  function image(path) {
    if (!imgCache.has(path)) imgCache.set(path, call('image', { path }).then(r => r.url));
    return imgCache.get(path);
  }
  function snack(text) {
    document.querySelectorAll('.snack').forEach(s => s.remove());
    const s = document.createElement('div'); s.className = 'snack'; s.textContent = text; document.body.appendChild(s);
    setTimeout(() => s.remove(), 3200);
  }
  const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const mentions = s => s.replace(/@\[([^\[\]\r\n]{1,100})\]\((?:all|[upt]:[0-9a-fA-F-]{36}|[0-9a-fA-F-]{36})\)/g, '@$1');
  // A poll message is "[poll]{json}" and its Votes hold voter keys (NIKs in old rows): never shown raw. "Poll: <question>",
  // or just "Poll" when the JSON has no readable question. Same wording as the Dashboard snippet; nothing else of the JSON is read.
  function pollLine(s) {
    let q = '';
    try { const o = JSON.parse(s.slice(6)); if (o && typeof o.Question === 'string') q = mentions(o.Question).split(/\s+/).filter(Boolean).join(' '); } catch { /* not JSON, or too deep */ }
    return q ? 'Poll: ' + (q.length > 100 ? q.slice(0, 100).trimEnd() + '…' : q) : 'Poll';
  }
  // Chat text as people read it: mention tokens "@[Name](u:id)" / "@[all](all)" / project and task links → "@Name";
  // polls, shared notes and stickers (stored as "[poll]{json}", "[note]{json}", "fluent:slug") → a short label, never the raw payload.
  const plainChat = (s, type) => {
    const t = String(s ?? '');
    if (type === 'sticker') return 'Sticker';
    if (t.startsWith('[poll]')) return pollLine(t);
    if (t.startsWith('[note]')) return 'Shared a note';
    return mentions(t);
  };

  // A ticket reply carries a clientRequestId: Send again with the same words keeps it, so iDesk stores it once.
  const unsent = new Map();
  async function ticketReply(ref, text) {
    let t = unsent.get(ref);
    if (t?.text !== text) unsent.set(ref, t = { text, id: crypto.randomUUID() });
    const res = await api('POST', `api/tickets/${ref}/reply`, { content: text, clientRequestId: t.id });
    if (res.ok) unsent.delete(ref);
    return res;
  }

  // A chat reply quotes the message it answers. When that message was deleted meanwhile the server answers 404: the same
  // words go without the quote rather than being lost. (The Windows toast's twin: Core/QuotedReply.cs.)
  async function chatReply(api, room, text, quote) {
    const path = `api/chat/rooms/${room}/messages`, body = { content: text, idempotencyKey: crypto.randomUUID() };
    const res = await api('POST', path, quote ? { ...body, replyToId: quote } : body);
    return quote && res.status === 404 ? api('POST', path, body) : res;
  }

  // Official mail tags (server, strongest first). The "[URGENT] " a subject starts with is the chip instead.
  const stripTags = (s, tags) => (tags || []).length ? String(s ?? '').replace(new RegExp('^\\s*(\\[(' + tags.filter(t => /^[a-z]+$/.test(t)).join('|') + ')\\]\\s*)+', 'i'), '') : String(s ?? '');
  const tagChips = tags => (tags || []).map(t => `<span class="ntag ${esc(t)}" title="Official tag">${esc(String(t).toUpperCase())}</span>`).join('');
  // A mail notification's title is its sender; its body is "subject — preview".
  const mailSubject = (body, tags) => stripTags(body, tags).split(' — ')[0].trim();
  const mailPreview = (body, tags) => { const s = stripTags(body, tags), at = s.indexOf(' — '); return at < 0 ? s : s.slice(at + 3); };

  window.app = {
    post, api, image, snack, esc, plainChat, ticketReply, chatReply, stripTags, tagChips, mailSubject, mailPreview,
    on: (type, h) => (handlers[type] = handlers[type] || []).push(h),
    syncMax: () => syncMax(),
    ready: () => post({ type: 'ready' }),
  };
  // Maximise (1.4.0): □ in the title bar ([data-max]) becomes Restore when maximised; html.max = maximised.
  let canMax = null;
  function winState(m) {
    if (m.canMax !== undefined) canMax = !!m.canMax;
    document.documentElement.classList.toggle('max', !!m.max);
    syncMax();
  }
  function syncMax() {
    const max = document.documentElement.classList.contains('max');
    document.querySelectorAll('[data-max]').forEach(b => {
      if (canMax === false) { b.hidden = true; return; }
      // The Inbox's full screen goes back to its small window (1.6.0): it says so and shows ⤡.
      const small = b.hasAttribute('data-small');
      b.title = max ? (small ? 'Back to the small window' : 'Restore') : 'Maximize';
      b.setAttribute('aria-label', b.title);
      if (b.dataset.icon !== String(max)) { b.dataset.icon = String(max); b.innerHTML = window.IC ? IC(max ? (small ? 'minimize-2' : 'copy') : 'square') : ''; }
    });
  }
  document.addEventListener('click', e => { if (e.target.closest('[data-max]')) post({ type: 'maximize' }); });

  // Borderless windows: the HTML title bar moves the window (buttons inside it don't). Once Windows runs the move
  // loop the page never sees the first click's mouseup, so a double-click on the header is detected by timing.
  let lastDown = { t: 0, x: 0, y: 0 };
  document.addEventListener('mousedown', e => {
    if (e.button !== 0) return;
    const bar = e.target.closest('[data-drag]');
    if (!bar || e.target.closest('button,input,a,[data-nodrag]')) return;
    e.preventDefault();
    const now = Date.now(), dbl = now - lastDown.t < 500 && Math.abs(e.screenX - lastDown.x) < 6 && Math.abs(e.screenY - lastDown.y) < 6;
    lastDown = dbl ? { t: 0, x: 0, y: 0 } : { t: now, x: e.screenX, y: e.screenY };
    if (dbl && document.querySelector('[data-max]:not([hidden])')) post({ type: 'maximize' });
    else post({ type: 'drag' });
  });
  document.addEventListener('keydown', e => { if (e.key === 'Escape' && document.body.dataset.esc !== 'off') post({ type: 'close' }); });
})();

// Icons: Lucide, the same set and names as iPop web (IPop.Web/Services/NotificationModules.cs).
// IC() returns a placeholder; lucide.createIcons() turns it into the SVG (run after every render).
// Motion is reduced only when the person chose Animations "Reduced" (html.reduce-motion, set from the theme message).
window.reducedMotion = () => document.documentElement.classList.contains('reduce-motion');
window.IC = (name, cls) => `<i data-lucide="${name}"${cls ? ` class="${cls}"` : ''}></i>`;
window.icons = () => { try { window.lucide && window.lucide.createIcons({ attrs: { 'stroke-width': 1.9 } }); } catch { } };
// Freshly rendered title bars get the right □ / Restore icon too.
new MutationObserver(() => { if (document.querySelector('[data-max]:not([data-icon])')) app.syncMax(); if (document.querySelector('i[data-lucide]')) window.icons(); })
  .observe(document.documentElement, { childList: true, subtree: true });
window.ICON = {
  mail: IC('mail'), tickets: IC('life-buoy'), calendar: IC('video'), news: IC('newspaper'), projects: IC('kanban'),
  notes: IC('notebook-pen'), calls: IC('phone'), chat: IC('message-circle'), system: IC('bell'),
  x: IC('x'), min: IC('minus'), max: IC('square'), check: IC('check'), gear: IC('settings'), readAll: IC('check-check'),
};
window.MOD = {
  mail: { c: 'var(--mail)', n: 'Mail' }, tickets: { c: 'var(--tix)', n: 'iDesk' }, calendar: { c: 'var(--cal)', n: 'Calendar' },
  news: { c: 'var(--news)', n: 'News & memos' }, projects: { c: 'var(--proj)', n: 'Projects' }, notes: { c: 'var(--notes)', n: 'Notes' },
  calls: { c: 'var(--calls)', n: 'Calls' }, chat: { c: 'var(--chat)', n: 'Chat' }, system: { c: 'var(--sys)', n: 'iPop' },
};
// One word to call someone by, never an initial (BIGIS 467). The page-side twin of PersonName.First (IPop.Application), which
// the app itself uses; tests/notifier-first-name.test.cjs runs the C# cases against this. "A. Mu'in" → "Mu'in".
window.firstName = name => {
  const raw = String(name ?? '');
  let words = raw.trim().split(' ').filter(Boolean);
  // HRIS names arrive in capitals: title case them, keeping vowel-less initials ("KD") as written.
  if (!/\p{Ll}/u.test(raw)) words = words.map(w => {
    if (w.length <= 3 && !/[AEIOUY]/.test(w)) return w;
    const c = [...w.toLowerCase()];
    return c.map((ch, i) => i === 0 || '-.'.includes(c[i - 1]) || (c[i - 1] === "'" && (i <= 2 || '-.'.includes(c[i - 3]))) ? ch.toUpperCase() : ch).join('');
  });
  const isName = w => !w.endsWith('.') && w.split('.').some(p => (p.match(/\p{L}/gu) || []).length > 1);
  return words.find(isName) ?? words.join(' ');
};
window.initials = name => String(name || '?').split(/\s+/).filter(Boolean).slice(0, 2).map(w => w[0]).join('').toUpperCase();
window.avatarColor = name => { const p = ['#c2442e', '#7c4dd8', '#2563eb', '#1f8fa6', '#2e9e5b', '#d19a2a', '#a0457a', '#4f6b8f', '#5562b8']; let h = 0; for (const c of String(name || '')) h = (h * 31 + c.charCodeAt(0)) >>> 0; return p[h % p.length]; };
// 24 h clock in the PC's own separator ("16.38" / "16:38"); other days "20 Nov 16.38".
window.timeShort = iso => { const d = new Date(iso); const now = new Date(); const same = d.toDateString() === now.toDateString(); const t = d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }); return same ? t : d.toLocaleDateString('en-GB', { day: 'numeric', month: 'short' }) + ' ' + t; };
