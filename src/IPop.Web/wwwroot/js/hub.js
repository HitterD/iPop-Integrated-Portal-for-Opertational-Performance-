// The Hub (BIGIS 68): page glue that is cheaper in the browser than through Blazor.
//  • mount(root, dotnet): icons + pictures for anything Blazor adds under the Hub root (one MutationObserver),
//    attention (tab visible AND window focused → read marking, like Chat), Esc, and the compact
//    Resolution bar once the full panel scrolls out of view.
//  • after(postId): scroll to and flash a post (sent, linked, jumped to) in the view on screen.
//  • open(): fetch a file with the bearer token, then open it in a tab or save it.
window.ipopHub = (() => {
  let st = null;

  function hydrate() {
    if (!st) return;
    if (window.ipop && ipop.icons) ipop.icons(st.root);
    if (st.token && window.ipop && ipop.mailImages && st.root.querySelector('img[data-ipop-att]:not([src])'))
      ipop.mailImages.hydrate(null, st.base, st.token);
  }

  // A menu that would hide under the composer opens upward instead.
  function fitPopovers() {
    if (!st) return;
    const comp = st.root.querySelector('.hb-comp');
    const limit = comp ? comp.getBoundingClientRect().top : innerHeight;
    st.root.querySelectorAll('.hb-scroll .hb-pop:not([data-hb-fit])').forEach(p => {
      p.setAttribute('data-hb-fit', '1');
      if (p.getBoundingClientRect().bottom > limit - 6) p.classList.add('hb-up');
    });
  }

  function attention() {
    if (!st) return;
    const now = document.visibilityState === 'visible' && document.hasFocus();
    if (now === st.attentive) return;
    st.attentive = now;
    st.dotnet.invokeMethodAsync('OnAttention', now).catch(() => {});
  }

  // Capture phase: the mention popup is looked up before anything gets a chance to close it. Blazor's own key
  // listener may run before ours (it does on a second visit to the page).
  function onKeyFirst(e) { if (st && e.key === 'Escape') st.mentionOpen = !!document.querySelector('.hb-mbox'); }

  function onKey(e) {
    if (!st || e.defaultPrevented) return;
    // @mention popup: arrows move the highlight, Enter/Tab picks it, Esc closes it (the textarea keeps focus).
    const box = e.target && e.target.matches && e.target.matches('textarea[data-hb-mention]') && document.querySelector('.hb-mbox');
    if (box && ['ArrowDown', 'ArrowUp', 'Enter', 'Tab'].includes(e.key) && !e.shiftKey) {
      const items = [...box.querySelectorAll('.hb-pr')];
      if (items.length) {
        e.preventDefault();
        let i = items.findIndex(x => x.classList.contains('hot'));
        if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
          items.forEach(x => x.classList.remove('hot'));
          i = (i + (e.key === 'ArrowDown' ? 1 : -1) + items.length) % items.length;
          items[i].classList.add('hot'); items[i].scrollIntoView({ block: 'nearest' });
        } else (items[i] || items[0]).click();
        return;
      }
    }
    // Only the popup closes (the composer does it).
    if (e.key === 'Escape' && st.mentionOpen && e.target && e.target.matches && e.target.matches('textarea[data-hb-mention]')) return;
    // An edit box closes itself on Esc; passing it on would also step back a view.
    if (e.key === 'Escape' && e.target && e.target.matches && e.target.matches('.hb-edit-post textarea, .hb-pt.editing textarea')) return;
    const viewer = document.querySelector('.hb-viewer');
    if (viewer && (e.key === 'ArrowLeft' || e.key === 'ArrowRight') && !(e.target && e.target.matches && e.target.matches('input,textarea'))) {
      const b = viewer.querySelector(e.key === 'ArrowLeft' ? '.hb-nav-a.l' : '.hb-nav-a.r');
      if (b) { e.preventDefault(); b.click(); }
      return;
    }
    if (e.key !== 'Escape') return;
    st.dotnet.invokeMethodAsync('OnEscape').catch(() => {});
  }

  // Compact "Resolution · 4 points" bar under the header once the panel has scrolled away.
  function watchResolution() {
    if (!st) return;
    const sc = st.root.querySelector('#hb-scroll'), res = st.root.querySelector('#hb-res'), pane = st.root.querySelector('.hb-pane');
    if (st.io) { st.io.disconnect(); st.io = null; }
    st.watched = res;
    if (!sc || !res || !pane) { if (pane) pane.classList.remove('res-out'); return; }
    st.io = new IntersectionObserver(([e]) => pane.classList.toggle('res-out', !e.isIntersecting && e.boundingClientRect.top < e.rootBounds.top + 4),
      { root: sc, threshold: 0 });
    st.io.observe(res);
  }

  // Scrolls the view on screen (the topic, or the focused reply lying over it) to the first match.
  function scrollIn(selector, gap) {
    const box = document.querySelector('.hubx .hb2-view.on .hb-scroll');
    const el = box && box.querySelector(selector);
    if (!el) return null;
    const top = el.getBoundingClientRect().top - box.getBoundingClientRect().top + box.scrollTop;
    box.scrollTo({ top: Math.max(0, top - gap), behavior: matchMedia('(prefers-reduced-motion: reduce)').matches ? 'auto' : 'smooth' });
    return el;
  }

  return {
    mount(root, dotnet, apiBase, token) {
      this.unmount();
      if (!root) return;
      st = { root, dotnet, base: String(apiBase || ''), token, attentive: null, io: null, watched: null };
      let queued = false;
      st.mo = new MutationObserver(() => {
        if (queued) return;
        queued = true;
        requestAnimationFrame(() => {
          queued = false;
          hydrate();
          fitPopovers();
          const res = st && st.root.querySelector('#hb-res');
          if (st && res !== st.watched) watchResolution();
        });
      });
      st.mo.observe(root, { childList: true, subtree: true });
      st.later = () => setTimeout(attention, 0);
      window.addEventListener('focus', attention);
      window.addEventListener('blur', st.later);
      document.addEventListener('visibilitychange', attention);
      document.addEventListener('keydown', onKeyFirst, true);
      document.addEventListener('keydown', onKey);
      hydrate();
      watchResolution();
      attention();
      return st.attentive;
    },
    token(t) { if (st) { st.token = t; hydrate(); } },
    unmount() {
      if (!st) return;
      st.mo.disconnect();
      if (st.io) st.io.disconnect();
      window.removeEventListener('focus', attention);
      window.removeEventListener('blur', st.later);
      document.removeEventListener('visibilitychange', attention);
      document.removeEventListener('keydown', onKeyFirst, true);
      document.removeEventListener('keydown', onKey);
      st = null;
    },
    attentive() { return document.visibilityState === 'visible' && document.hasFocus(); },
    toTop() { const sc = document.getElementById('hb-scroll'); if (sc) sc.scrollTo({ top: 0, behavior: 'smooth' }); },
    toReplies() { scrollIn('.hb2-bar, .hb2-none', 12); },
    after(postId) {
      if (!postId) return;
      // A frame later: the pieces that open a folded group render after the page asked.
      requestAnimationFrame(() => {
        const el = scrollIn('[data-post="' + postId + '"]', 90);
        if (el) { el.classList.remove('flash'); void el.offsetWidth; el.classList.add('flash'); }
      });
    },
    focus(id, end) {
      const el = typeof id === 'string' ? document.getElementById(id) : id;
      if (!el) return;
      el.focus();
      if (end && 'value' in el) { const n = el.value.length; el.setSelectionRange(n, n); }
    },
    caret(id) { const el = document.getElementById(id); return el ? (el.selectionStart ?? 0) : 0; },
    setCaret(id, pos) { const el = document.getElementById(id); if (el) { el.focus(); el.setSelectionRange(pos, pos); } },
    grow(id) { const el = document.getElementById(id); if (el) { el.style.height = 'auto'; el.style.height = Math.min(el.scrollHeight, 240) + 'px'; } },
    copy(text) { return navigator.clipboard ? navigator.clipboard.writeText(text).then(() => true, () => false) : Promise.resolve(false); },
    // Files live behind /api/attachments, which wants the bearer token: fetch, then open (pictures, PDF) or save.
    // A blob: URL runs at the app's own origin (the server's CSP sandbox doesn't come along), so only types that
    // can't run code are ever opened: the blob is rebuilt with a type from this list, anything else downloads.
    async open(apiBase, token, id, name, inTab) {
      const base = String(apiBase || '').replace(/\/+$/, '');
      // Open the tab now, while the click still counts as a user gesture; fill it once the file is here.
      let tab = inTab ? window.open('', '_blank') : null;
      if (tab) { try { tab.opener = null; } catch { } }   // noopener: the new tab can't reach back into iPop
      const res = await fetch(`${base}/api/attachments/${id}`, { headers: token ? { Authorization: 'Bearer ' + token } : {} });
      if (!res.ok) { if (tab) tab.close(); throw new Error('download failed ' + res.status); }
      const type = ipopHub.safeType(res.headers.get('content-type'));
      const blob = new Blob([await res.arrayBuffer()], { type: type || 'application/octet-stream' });
      const url = URL.createObjectURL(blob);
      if (tab && type) { tab.location.replace(url); }
      else {
        if (tab) tab.close();
        const a = document.createElement('a'); a.href = url; a.download = name || 'file'; a.rel = 'noopener';
        document.body.appendChild(a); a.click(); a.remove();
      }
      setTimeout(() => URL.revokeObjectURL(url), 60000);
    },
    /// The only types opened in a tab: raster pictures, PDF, plain video. Lower-cased, parameters dropped.
    safeType(header) {
      const t = String(header || '').split(';')[0].trim().toLowerCase();
      return ['image/png', 'image/jpeg', 'image/gif', 'image/webp', 'application/pdf', 'video/mp4', 'video/webm'].includes(t) ? t : null;
    }
  };
})();

// Video thumbnails show their length once the metadata arrives (the stream is ranged, so only the start loads).
document.addEventListener('loadedmetadata', e => {
  const v = e.target;
  if (!(v instanceof HTMLVideoElement) || !v.classList.contains('hb-vthumb')) return;
  const d = v.closest('.hb-video') && v.closest('.hb-video').querySelector('.hb-dur');
  if (d && isFinite(v.duration)) { const s = Math.round(v.duration); d.textContent = `${Math.floor(s / 60)}:${String(s % 60).padStart(2, '0')}`; d.hidden = false; }
}, true);
