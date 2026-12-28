// The Inbox reading pane's mail body (split out of inbox.js, file size): window.inboxMailFrame(iframe, html).
(function () {
  const { post } = window.app;
  // Mail HTML: isolated (no scripts, no remote loads), as the popups do it (popup.js mailFrame).
  function mailFrame(frame, html) {
    const dark = document.documentElement.classList.contains('dark'), large = document.documentElement.classList.contains('large');
    frame.srcdoc = `<!doctype html><html><head><meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src data:; style-src 'unsafe-inline'"><base target="_blank"><style>
      html,body{margin:0;padding:0;background:transparent;color:${dark ? '#d1d1d6' : '#3c3c43'};font:${large ? 19 : 16.5}px/1.65 "Segoe UI Variable Text","Segoe UI",system-ui,sans-serif;word-break:break-word;overflow:hidden}
      p{margin:0 0 12px} img{max-width:100%;height:auto;border-radius:8px} a{color:${dark ? '#5ee08a' : '#1c7a44'}} table{max-width:100%}
      blockquote{margin:8px 0;padding-left:10px;border-left:3px solid rgba(120,120,128,.35);color:#8e8e93}
      </style></head><body>${html || ''}</body></html>`;
    frame.onload = async () => {
      const doc = frame.contentDocument; if (!doc) return;
      const fit = () => { frame.style.height = doc.documentElement.scrollHeight + 'px'; };
      for (const img of doc.querySelectorAll('img')) {
        const src = img.getAttribute('src') || '';
        const m = src.match(/\/?(api\/attachments\/[0-9a-fA-F-]{36})/);
        if (m) { const url = await app.image(m[1]); if (url) img.src = url; else img.remove(); }
        else if (!src.startsWith('data:')) img.remove();
        img.onload = fit;
      }
      doc.addEventListener('click', e => {
        const a = e.target.closest('a'); if (!a) return;
        e.preventDefault();
        const href = a.getAttribute('href') || '';
        if (/^https?:|^mailto:/i.test(href)) post({ type: 'openUrl', url: href });
        else if (href.startsWith('/')) post({ type: 'openIPop', path: href });
      });
      fit(); setTimeout(fit, 300);
    };
  }
  window.inboxMailFrame = mailFrame;
})();
