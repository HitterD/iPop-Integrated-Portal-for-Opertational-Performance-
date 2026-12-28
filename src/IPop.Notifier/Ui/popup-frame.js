// Notifier popup › mail / article HTML frame, NAS links and the picture viewer (split out of popup.js, BIGIS 71).
// Mail HTML is isolated (no scripts, no remote loads); inline images come through the app (app.image).
(function () {
  const { image, esc, post, snack } = window.app;
  const openIPop = path => post({ type: 'openIPop', path: path || '/notifications' });
  // ── mail HTML: isolated, no scripts, no remote loads; inline images and NAS links handled here ──
  // opts.max = the full layout; opts.onFit runs after the frame took its height (the stack card resizes).
  async function mailFrame(frame, html, opts = {}) {
    const dark = document.documentElement.classList.contains('dark'), max = !!opts.max, size = opts.onFit || (() => { });
    const cs = getComputedStyle(document.documentElement);
    // Full layout (mockup screen 7): mail 16/1.7, a news article 18/1.75 in a book face; Large text adds 2 px.
    const article = frame.hasAttribute('data-article'), big = document.documentElement.classList.contains('large') ? 2 : 0;
    const fs = max ? (article ? 18 : 16) + big : (parseFloat(cs.getPropertyValue('--fs-body')) || 16);
    const ink = max ? (dark ? '#d1d1d6' : '#3c3c43') : (dark ? '#d1d1d6' : '#3c3c43');
    const face = max && article ? '"Iowan Old Style","Charter","Georgia",serif' : '"Segoe UI Variable Text","Segoe UI",system-ui,sans-serif';
    frame.srcdoc = `<!doctype html><html><head><meta charset="utf-8"><base target="_blank"><style>
      html,body{margin:0;padding:0;background:transparent;color:${ink};font:${fs}px/${max ? (article ? 1.75 : 1.7) : 1.55} ${face};word-break:break-word;overflow:hidden}
      p{margin:0 0 ${max ? (article ? 16 : 14) : 10}px}
      img{max-width:100%;height:auto;border-radius:8px;cursor:zoom-in} a{color:${dark ? '#5ee08a' : '#1c7a44'}} table{max-width:100%}
      blockquote{margin:8px 0;padding-left:10px;border-left:3px solid rgba(120,120,128,.35);color:#8e8e93}
      details.mail-quote>summary{cursor:pointer;color:#8e8e93;list-style:none}
      </style></head><body>${html}</body></html>`;
    frame.onload = async () => {
      const doc = frame.contentDocument; if (!doc) return;
      const fit = () => { frame.style.height = doc.documentElement.scrollHeight + 'px'; size(); };
      for (const img of doc.querySelectorAll('img')) {
        const src = img.getAttribute('src') || '';
        const m = src.match(/\/?(api\/attachments\/[0-9a-fA-F-]{36})/);
        if (m) { const url = await image(m[1]); if (url) img.src = url; else img.remove(); }
        else if (!src.startsWith('data:')) img.remove();
        img.onload = fit;
        img.addEventListener('click', () => viewer(img.src));
      }
      doc.addEventListener('click', e => {
        const a = e.target.closest('a'); if (!a) return;
        e.preventDefault();
        const href = a.getAttribute('href') || '';
        const nas = nasOf(href);
        if (nas) return nasMenu(a, nas.server, nas.path, frame);
        if (/^https?:|^mailto:/i.test(href)) post({ type: 'openUrl', url: href });
        else if (href.startsWith('/')) openIPop(href);
      });
      fit();
      setTimeout(fit, 300);
    };
  }

  // iPop Files links (/files?server=spj&path=…) and \\NAS paths → the Open in File Explorer menu.
  function nasOf(href) {
    try {
      const u = new URL(href, 'https://x/');
      if (/\/files$/.test(u.pathname) && u.searchParams.get('server')) return { server: u.searchParams.get('server'), path: u.searchParams.get('path') || '/' };
    } catch { }
    const unc = href.replace(/^file:\/*/i, '\\\\').replace(/\//g, '\\');
    const m = unc.match(/^\\\\(192\.168\.2\.16|10\.12\.2\.6|10\.11\.2\.6|10\.14\.2\.16|192\.168\.2\.17)\\(.+)$/);
    if (m) return { unc: decodeURIComponent(unc) };
    return null;
  }
  const NAS = { spj: '192.168.2.16', krw: '10.12.2.6', jtb: '10.11.2.6', smg: '10.14.2.16', ict: '192.168.2.17' };
  function nasMenu(anchor, server, path, frame) {
    document.querySelectorAll('.menu').forEach(m => m.remove());
    const nas = typeof server === 'object' ? server : { server, path };
    const unc = nas.unc || (NAS[nas.server] ? '\\\\' + NAS[nas.server] + (nas.path || '').replace(/\//g, '\\') : null);
    const r = anchor.getBoundingClientRect(), off = frame ? frame.getBoundingClientRect() : { left: 0, top: 0 };
    const m = document.createElement('div'); m.className = 'menu';
    m.style.left = Math.min(window.innerWidth - 260, r.left + off.left) + 'px';
    m.style.top = Math.min(window.innerHeight - 160, r.bottom + off.top + 6) + 'px';
    m.innerHTML = `${unc ? '<button data-k="exp">' + IC('folder-open') + 'Open in File Explorer</button>' : ''}${nas.server ? '<button data-k="web">' + IC('globe') + 'Open in browser</button>' : ''}${unc ? '<button data-k="copy">' + IC('copy') + 'Copy network path</button>' : ''}<small>${esc(unc || nas.path)}</small>`;
    document.body.appendChild(m);
    m.onclick = e => {
      const k = e.target.closest('button')?.dataset.k; m.remove();
      if (k === 'exp') post({ type: 'explorer', unc });
      if (k === 'web') openIPop(`/files?server=${encodeURIComponent(nas.server)}&path=${encodeURIComponent(nas.path)}`);
      if (k === 'copy') { post({ type: 'copy', text: unc }); snack('Network path copied'); }
    };
    setTimeout(() => document.addEventListener('click', () => m.remove(), { once: true }), 0);
  }

  function viewer(src) {
    if (!src) return;
    const v = document.createElement('div'); v.className = 'viewer'; v.innerHTML = `<img src="${src}" alt="">`;
    v.onclick = () => v.remove(); document.body.appendChild(v);
  }

  window.popupFrame = { mailFrame, nasMenu, viewer };
})();
