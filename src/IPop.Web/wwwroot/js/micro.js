// App-wide micro-interactions that need the DOM (approved demo: docs/mockups/ipop-apple/micro-interactions.html).
// Everything here is decoration: it observes what Blazor renders and adds motion around it, never
// changes state. Respects prefers-reduced-motion. Exposed as window.ipopMicro for components that
// want a one-off effect (pop, bump, row exit, fly, count-up).
window.ipopMicro = (() => {
  const reduced = () => !!(window.matchMedia && matchMedia('(prefers-reduced-motion: reduce)').matches);
  const ease = 'cubic-bezier(.16,1,.3,1)';

  /** Restart a CSS animation class on an element. */
  function replay(el, cls) {
    if (!el || reduced()) return;
    el.classList.remove(cls);
    void el.offsetWidth;
    el.classList.add(cls);
    el.addEventListener('animationend', () => el.classList.remove(cls), { once: true });
  }

  // ── 5. Sliding indicator for segmented controls and tabs ──
  const SLIDERS = [
    ['.apple-segmented', '.seg-btn', '.active', ''],
    ['.cal-seg', '.cal-seg-item', '.on', ''],
    ['.seg', '.seg-item, button', '.on, .active', ''],
    ['.nm-tabs', '.nm-tab:not(.cat)', '.on', 'mi-pill'],
    ['.size-seg', 'button', '.on', ''],
    ['.fx-seg', 'button', '.on, .active', ''],
    ['.adm-seg', 'button', '.on, [aria-checked="true"]', ''],
    ['.nt-seg', 'button', '.on, .active', ''],
    ['.td-seg', 'button', '.on, .active', ''],
    // Tickets (docs/mockups/ipop-apple/tickets.html): Open/All, priority, category and hardware chips.
    ['.tk-seg', 'button', '.on', ''],
    ['.tk-prio', 'button', '.on', ''],
    ['.tk-chips', '.chip', '.on', 'mi-pill'],
  ];
  function placeSlider(root, itemSel, onSel) {
    let ind = root.querySelector(':scope > .mi-ind');
    const on = [...root.querySelectorAll(':scope > ' + itemSel.split(',').map(s => s.trim()).join(', :scope > '))].find(b => b.matches(onSel));
    if (!on) { if (ind) ind.style.opacity = '0'; if (root.classList.contains('mi-live')) root.classList.remove('mi-live'); return; }
    if (!ind) {
      ind = document.createElement('span');
      ind.className = 'mi-ind';
      ind.setAttribute('aria-hidden', 'true');
      ind.style.transition = 'none';
      root.prepend(ind);
      requestAnimationFrame(() => { ind.style.transition = ''; });
    }
    ind.style.opacity = '1';
    ind.style.left = on.offsetLeft + 'px';
    ind.style.top = on.offsetTop + 'px';
    ind.style.width = on.offsetWidth + 'px';
    ind.style.height = on.offsetHeight + 'px';
    if (!root.classList.contains('mi-live')) root.classList.add('mi-live');
  }
  // One document walk for all slider kinds (this runs after every render; big pages such as a 300-row
  // project table have ~18k nodes, and 13 separate querySelectorAll passes cost ~30 ms per tick).
  const SLIDER_ALL = SLIDERS.map(s => s[0]).join(', ');
  function scanSliders() {
    for (const root of document.querySelectorAll(SLIDER_ALL)) {
      if (!root.isConnected || !root.offsetParent) continue;
      for (const [rootSel, itemSel, onSel, extra] of SLIDERS) {
        if (!root.matches(rootSel)) continue;
        if (!root.classList.contains('mi-slider')) { root.classList.add('mi-slider'); if (extra) root.classList.add(extra); }
        placeSlider(root, itemSel, onSel);
      }
    }
  }

  // ── 21. Sidebar glide ──
  function placeGlide() {
    const side = document.querySelector('.sidebar');
    if (!side) return;
    const active = side.querySelector('.nav-item.active');
    let glide = side.querySelector('.nav-glide:not(.out)');
    if (!active) {
      if (glide) glide.style.opacity = '0';
      document.documentElement.style.removeProperty('--tab-curve');
      document.documentElement.style.removeProperty('--panel-corner');
      return;
    }
    if (!glide) {
      glide = document.createElement('span');
      glide.className = 'nav-glide';
      glide.setAttribute('aria-hidden', 'true');
      glide.style.transition = 'none';
      // Navy shell: inside the scrolling menu (.nav-scroll) so the tab scrolls with its row.
      const host = side.querySelector('.nav-scroll') || side;
      host.style.position = host.style.position || 'relative';
      host.prepend(glide);
      side.classList.add('mi-glide');
      watchNavLayout(host);
      requestAnimationFrame(() => { glide.style.transition = ''; });
    }
    // A pressed item that has now become active (or a press that led nowhere) drops its marker.
    side.querySelectorAll('.nav-item.mi-tab-to').forEach(n => {
      if (n === active || Date.now() - (+n.dataset.miTabAt || 0) > 1500) { n.classList.remove('mi-tab-to'); delete n.dataset.miTabAt; }
    });
    const pending = side.querySelector('.nav-item.mi-tab-to');
    if (pending) return; // keep the tab where the press put it until the page arrives
    // classList.remove/dataset writes fire the MutationObserver even when nothing changes, and this
    // runs from that observer: unguarded it re-scheduled itself every frame, forever.
    if (side.classList.contains('tab-pending')) side.classList.remove('tab-pending');
    // Navy shell (css/shell/friendly.css): the pill is the open-page tab.
    if (side.classList.contains('nav-tab') && !(window.ipop && ipop.mobile && ipop.mobile.isMobile())) {
      moveTab(side, glide, active);
      return;
    }
    const s = side.getBoundingClientRect(), a = active.getBoundingClientRect();
    glide.style.opacity = '1';
    glide.style.left = (a.left - s.left) + 'px';
    glide.style.right = 'auto';
    glide.style.width = a.width + 'px';
    glide.style.height = a.height + 'px';
    glide.style.transform = `translateY(${a.top - s.top + side.scrollTop}px)`;
  }

  // The tab must follow the menu's layout, not only DOM changes: a collapse or expand, a window resize, the Christmas
  // tree or a late web font all move rows (or widen the menu) without touching a class the observer below watches.
  let navWatch;
  function watchNavLayout(host) {
    if (navWatch) navWatch.disconnect();
    if (typeof ResizeObserver === 'function') {
      navWatch = new ResizeObserver(schedule);
      navWatch.observe(host);
      host.querySelectorAll('.nav-group').forEach(g => navWatch.observe(g));
    }
    if (document.fonts && document.fonts.ready) document.fonts.ready.then(schedule);
  }

  // Where `item` sits inside `host`, from layout offsets summed up the offsetParent chain. item.offsetTop alone is
  // measured from the nearest positioned ancestor, and any group that is `position: relative` (the Christmas tree
  // group is) made it the group's own top, so the tab landed rows above the open page.
  function offsetIn(item, host) {
    let top = 0, left = 0, el = item;
    while (el && el !== host) {
      top += el.offsetTop; left += el.offsetLeft;
      el = el.offsetParent;
    }
    if (el === host) return { top, left };
    // host is not an ancestor in the offsetParent chain (it should always be): fall back to the on-screen boxes.
    const a = item.getBoundingClientRect(), h = host.getBoundingClientRect();
    return { top: a.top - h.top + host.scrollTop, left: a.left - h.left + host.scrollLeft };
  }

  // The tab is measured from layout offsets, not the on-screen box, so a row that is mid hover-slide
  // can't leave a gap between the tab and the content panel. It always runs to the sidebar's edge.
  // Changing page: the old tab withdraws into the content panel and the new one grows out of it.
  function moveTab(side, glide, item) {
    const host = glide.parentElement;
    const { top, left } = offsetIn(item, host);
    const width = host.clientWidth - left, height = item.offsetHeight;
    const from = glide.dataset.top;
    // Only a change of page slides the tab; a collapse, resize or font swap just re-seats it.
    const href = item.getAttribute('href') || '';
    const moved = glide.dataset.href !== undefined && glide.dataset.href !== href;
    glide.dataset.href = href;
    const animate = moved && from !== undefined && +from !== top && !matchMedia('(prefers-reduced-motion: reduce)').matches;
    if (animate) {
      // The whole shape (rounded end and both curves) moves, so it is never cut square. The host
      // clips at the sidebar edge, which is where the content panel begins.
      const ghost = glide.cloneNode(false);
      ghost.classList.add('out');
      glide.after(ghost);
      ghost.animate([{ transform: 'none' }, { transform: `translateX(${width + 20}px)` }],
        { duration: 200, easing: 'cubic-bezier(.4, 0, 1, 1)', fill: 'forwards' }).onfinish = () => ghost.remove();
      glide.animate([{ transform: `translateX(${width + 20}px)` }, { transform: 'none' }],
        { duration: 340, delay: 70, easing: 'cubic-bezier(.16, 1, .3, 1)', fill: 'backwards' });
    }
    glide.dataset.top = top;
    glide.style.opacity = '1';
    glide.style.left = left + 'px';
    glide.style.right = 'auto';
    glide.style.width = width + 'px';
    glide.style.height = height + 'px';
    // `top`, never translateY: at 125%/150% a row falls between device pixels. Layout snaps a plain box to whole
    // pixels, a transformed one is anti-aliased, which left a grey line along the tab's upper and lower edge.
    glide.style.top = top + 'px';
    glide.style.transform = 'none';
    // Only now that the tab is placed: its lower curve adds to the menu's scroll height, so scrolling earlier
    // stopped short on the last row and left it under the "More" fade.
    if (from === undefined || +from !== top) revealNavItem(item, from !== undefined && moved);
    shapePanelCorner(item);
  }


  // Short screens: the menu scrolls with no scrollbar. Fade whichever edge hides rows and show the
  // "More" pill while rows sit below; bring a row the tab is moving to fully into view (with room
  // for the tab's curves). The tab lives inside the scroller, so it rides along either way.
  function navEdges(scroller) {
    const wrap = scroller && scroller.parentElement;
    if (!wrap || !wrap.classList.contains('nav-wrap')) return;
    const max = scroller.scrollHeight - scroller.clientHeight;
    wrap.classList.toggle('can-up', scroller.scrollTop > 2);
    wrap.classList.toggle('can-down', scroller.scrollTop < max - 2);
  }
  function revealNavItem(item, smooth) {
    const scroller = item.closest('.nav-scroll');
    if (!scroller || scroller.scrollHeight <= scroller.clientHeight) return;
    const room = 36, top = offsetIn(item, scroller).top, bottom = top + item.offsetHeight;
    let to = null;
    // The last row goes to the very end, so no "More" fade is left lying over it.
    const rows = scroller.querySelectorAll('.nav-item');
    if (item === rows[rows.length - 1]) to = scroller.scrollHeight;
    else if (top - room < scroller.scrollTop) to = top - room;
    else if (bottom + room > scroller.scrollTop + scroller.clientHeight) to = bottom + room - scroller.clientHeight;
    if (to === null) return;
    scroller.scrollTo({ top: to, behavior: smooth && !reduced() ? 'smooth' : 'auto' });
  }
  function onNavMore(e) {
    const more = e.target.closest && e.target.closest('.sidebar .nav-more');
    if (!more) return;
    const scroller = more.parentElement.querySelector('.nav-scroll');
    scroller.scrollBy({ top: scroller.clientHeight * 0.7, behavior: reduced() ? 'auto' : 'smooth' });
  }

  // The panel's rounded top-left corner and the tab's upper curve compete for the same spot when
  // the open page is the first menu item: shrink the corner (and, if still short of room, both curves) to the room between them.
  function shapePanelCorner(item) {
    const panel = document.querySelector('.main-panel');
    if (!panel) return;
    const scroller = item.closest('.nav-scroll');
    const r = item.getBoundingClientRect(), view = scroller ? scroller.getBoundingClientRect() : r;
    // Scrolled out of sight: the tab is gone, so the panel keeps its full corner.
    const gap = r.bottom <= view.top || r.top >= view.bottom ? 99 : Math.max(r.top, view.top) - panel.getBoundingClientRect().top;
    const curve = Math.max(0, Math.min(18, gap));
    const corner = Math.max(0, Math.min(26, gap - curve));
    const root = document.documentElement.style;
    root.setProperty('--tab-curve', curve + 'px');
    root.setProperty('--panel-corner', corner + 'px');
  }

  // ── 2. Badge bump when the number changes ──
  const BADGES = '.nav-count, .bell-btn .badge, .nm-badge, .tab-badge, .seg-badge, .nav-badge';
  const lastCount = new WeakMap();
  function scanBadges() {
    for (const b of document.querySelectorAll(BADGES)) {
      const v = b.textContent.trim();
      const prev = lastCount.get(b);
      lastCount.set(b, v);
      if (prev !== undefined && prev !== v && (parseInt(v, 10) || 0) > (parseInt(prev, 10) || 0)) replay(b, 'mi-bump');
    }
  }

  // ── 25. Tooltips: icon-only buttons with a title show a styled tip after a short pause ──
  let tipHost, tipTimer, tipFor;
  function tipTarget(el) {
    const btn = el && el.closest && el.closest('button[title], a[title], [data-mi-tip]');
    if (!btn) return null;
    const text = btn.getAttribute('data-mi-tip') || btn.getAttribute('title');
    if (!text) return null;
    // Only icon-only controls: a visible text label already explains itself.
    const label = [...btn.childNodes].some(n => n.nodeType === 3 && n.textContent.trim()) ||
      [...btn.children].some(c => !c.matches('svg, i, .lucide, .badge, .nav-count') && c.textContent.trim());
    if (label && !btn.hasAttribute('data-mi-tip')) return null;
    if (btn.title) { btn.setAttribute('data-mi-tip', btn.title); btn.setAttribute('aria-label', btn.getAttribute('aria-label') || btn.title); btn.removeAttribute('title'); }
    return btn;
  }
  function showTip(btn) {
    if (!tipHost) { tipHost = document.createElement('div'); tipHost.className = 'mi-tip-host'; tipHost.setAttribute('role', 'tooltip'); document.body.appendChild(tipHost); }
    tipHost.textContent = btn.getAttribute('data-mi-tip');
    const r = btn.getBoundingClientRect();
    tipHost.style.left = '0px'; tipHost.style.top = '0px';
    tipHost.classList.add('on');
    const w = tipHost.offsetWidth, h = tipHost.offsetHeight;
    let x = r.left + r.width / 2 - w / 2, y = r.top - h - 8;
    if (y < 6) y = r.bottom + 8;
    x = Math.max(6, Math.min(innerWidth - w - 6, x));
    tipHost.style.left = x + 'px'; tipHost.style.top = y + 'px';
  }
  function hideTip() { clearTimeout(tipTimer); tipFor = null; if (tipHost) tipHost.classList.remove('on'); }
  function onOver(e) {
    const btn = tipTarget(e.target);
    if (btn === tipFor) return;
    hideTip();
    if (!btn || matchMedia('(hover: none)').matches) return;
    tipFor = btn;
    // data-mi-tip-delay overrides the 400ms default (the reply quote waits 500ms: it is text you read, not a control).
    tipTimer = setTimeout(() => { if (tipFor === btn && btn.isConnected) showTip(btn); }, +btn.getAttribute('data-mi-tip-delay') || 400);
  }

  // ── 22. Page enter on module switch ──
  let lastPath = location.pathname.split('/')[1];
  function onNavigated() {
    const seg = location.pathname.split('/')[1];
    if (seg === lastPath) return;
    lastPath = seg;
    const main = document.querySelector('.main-panel') || document.querySelector('.main');
    const page = main && [...main.children].find(c => !c.matches('header, .topbar, .float-stack, .push-banner, .offline-banner, script'));
    hideTip();
    if (page) replay(page, 'mi-page-enter');
    const head = document.querySelector('.v6-topbar .tb-title');
    if (head) replay(head, 'mi-head-enter');
    const icon = document.querySelector('.sidebar.nav-tab .nav-item.active .lucide');
    if (icon) replay(icon, 'mi-tab-pop');
  }

  // Navy shell: move the tab the moment a menu item is pressed, not after the page has loaded,
  // so the sidebar answers instantly even when the next page takes a moment.
  function onNavPress(e) {
    const item = e.target.closest && e.target.closest('.sidebar.nav-tab .nav-item');
    if (!item || e.button !== 0 || item.classList.contains('active')) return;
    const side = item.closest('.sidebar');
    const glide = side.querySelector('.nav-glide:not(.out)');
    if (!glide || !!(window.ipop && ipop.mobile && ipop.mobile.isMobile())) return;
    moveTab(side, glide, item);
    side.querySelectorAll('.nav-item.mi-tab-to').forEach(n => n.classList.remove('mi-tab-to'));
    item.classList.add('mi-tab-to');
    side.classList.add('tab-pending');
    item.dataset.miTabAt = Date.now();
    setTimeout(schedule, 1600); // falls back to the real active item if the press went nowhere
  }

  // ── 29. Presence: ripple when a person turns online ──
  const lastPresence = new WeakMap();
  function scanPresence() {
    for (const d of document.querySelectorAll('.presence, .sdot, .pdot, .status-dot')) {
      const on = d.classList.contains('on');
      const was = lastPresence.get(d);
      lastPresence.set(d, on);
      if (was === false && on) replay(d, 'mi-online');
    }
  }

  // ── 16. Copy feedback: buttons labelled "Copy …" swap to a tick briefly ──
  function onClick(e) {
    const btn = e.target.closest && e.target.closest('button');
    if (!btn) return;
    const label = (btn.getAttribute('aria-label') || btn.getAttribute('data-mi-tip') || btn.textContent || '').trim();
    if (/^copy\b/i.test(label) && !btn.classList.contains('mi-copied')) {
      const icon = btn.querySelector('svg.lucide');
      btn.classList.add('mi-copied');
      let restore;
      if (icon && window.lucide && lucide.icons && lucide.icons.Check) {
        const tick = lucide.createElement(lucide.icons.Check);
        tick.setAttribute('class', icon.getAttribute('class'));
        icon.replaceWith(tick);
        restore = () => tick.replaceWith(icon);
      }
      setTimeout(() => { btn.classList.remove('mi-copied'); restore && restore(); }, 1500);
    }
    // 26. Theme toggle spin
    if (btn.matches('.theme-btn:not(.tut-help-btn)')) { btn.classList.add('mi-theme'); setTimeout(() => replay(btn, 'mi-spin'), 30); }
  }

  // ── 12. Windows file drag: highlight any registered drop zone ──
  const dropZones = new Set();
  function overlayFor(zone) {
    let ov = zone.querySelector(':scope > .mi-drop-ov');
    if (!ov) {
      ov = document.createElement('div');
      ov.className = 'mi-drop-ov';
      ov.setAttribute('aria-hidden', 'true');
      ov.innerHTML = `<div><div class="mi-drop-ic"></div><b>${zone.dataset.miDropTitle || 'Drop to attach'}</b><small>${zone.dataset.miDropHint || 'Images, PDF, Office files'}</small></div>`;
      if (window.lucide && lucide.icons && lucide.icons.Upload) ov.querySelector('.mi-drop-ic').appendChild(lucide.createElement(lucide.icons.Upload));
      zone.appendChild(ov);
    }
    return ov;
  }
  /** Mark an element as a file drop target (Chat composer, Mail composer, task drawer, Notes, News). */
  function registerDrop(zone, title, hint) {
    if (!zone) return;
    if (title) zone.dataset.miDropTitle = title;
    if (hint) zone.dataset.miDropHint = hint;
    if (dropZones.has(zone)) return;
    zone.classList.add('mi-drop-zone');
    if (title) zone.dataset.miDropTitle = title;
    if (hint) zone.dataset.miDropHint = hint;
    dropZones.add(zone);
    let depth = 0;
    const isFiles = e => e.dataTransfer && [...(e.dataTransfer.types || [])].includes('Files');
    zone.addEventListener('dragenter', e => { if (!isFiles(e)) return; depth++; overlayFor(zone); zone.classList.add('mi-drag-over'); });
    zone.addEventListener('dragleave', () => { if (--depth <= 0) { depth = 0; zone.classList.remove('mi-drag-over'); } });
    zone.addEventListener('drop', () => { depth = 0; zone.classList.remove('mi-drag-over'); }, true);
    window.addEventListener('dragend', () => { depth = 0; zone.classList.remove('mi-drag-over'); });
  }
  function unregisterDrop(zone) { if (zone) dropZones.delete(zone); }

  // ── 14. Paste placeholder (callers insert it while an image is processed) ──
  function pastePlaceholder(container) {
    const ph = document.createElement('span');
    ph.className = 'mi-paste-ph';
    ph.textContent = 'Adding image…';
    ph.contentEditable = 'false';
    return ph;
  }

  // ── Row exit for keyed lists: run the slide-out, then let Blazor remove it ──
  function leave(el) {
    return new Promise(res => {
      if (!el || reduced()) return res();
      el.style.maxHeight = el.offsetHeight + 'px';
      el.classList.add('mi-leaving');
      setTimeout(res, 300);
    });
  }
  function leaveSelector(sel) { return leave(document.querySelector(sel)); }

  /** Arc an element's clone into a target (favorites panel, bell). */
  function fly(fromEl, toEl, opts) {
    return new Promise(res => {
      if (!fromEl || !toEl || reduced() || !fromEl.animate) return res();
      const a = fromEl.getBoundingClientRect(), b = toEl.getBoundingClientRect();
      const ghost = fromEl.cloneNode(true);
      Object.assign(ghost.style, { position: 'fixed', left: a.left + 'px', top: a.top + 'px', width: a.width + 'px', height: a.height + 'px', margin: '0', zIndex: 10040, pointerEvents: 'none' });
      document.body.appendChild(ghost);
      const tx = b.left + b.width / 2 - (a.left + a.width / 2), ty = b.top + b.height / 2 - (a.top + a.height / 2);
      const end = (opts && opts.endScale) || .4;
      ghost.animate([
        { transform: 'none', opacity: 1 },
        { transform: `translate(${tx * .5}px, ${ty * .5 - 40}px) scale(1.1)`, offset: .5 },
        { transform: `translate(${tx}px, ${ty}px) scale(${end})`, opacity: .6 },
      ], { duration: 620, easing: ease }).onfinish = () => { ghost.remove(); replay(toEl, 'mi-bump'); res(); };
    });
  }

  /** Count a number up inside an element (Dashboard/Admin stats). */
  function countUp(el, to, ms) {
    if (!el) return;
    const target = Number(to) || 0;
    if (reduced()) { el.textContent = target.toLocaleString('en-US'); return; }
    const t0 = performance.now(), dur = ms || 750;
    const f = t => { const k = Math.min(1, (t - t0) / dur), v = Math.round(target * (1 - Math.pow(1 - k, 3)));
      el.textContent = v.toLocaleString('en-US'); if (k < 1) requestAnimationFrame(f); };
    requestAnimationFrame(f);
  }

  /** FLIP: call before a reorder, then call the returned function after the DOM moved. */
  function flipPrepare(container) {
    if (!container || reduced()) return () => {};
    const first = new Map([...container.children].map(e => [e.dataset.flipKey || e, e.getBoundingClientRect()]));
    return () => {
      for (const e of container.children) {
        const a = first.get(e.dataset.flipKey || e); if (!a) continue;
        const b = e.getBoundingClientRect(), dx = a.left - b.left, dy = a.top - b.top;
        if (dx || dy) e.animate([{ transform: `translate(${dx}px,${dy}px)` }, { transform: 'none' }], { duration: 380, easing: ease });
      }
    };
  }

  /** Photo grows from its thumbnail. */
  function zoomFrom(thumb, big) {
    if (!thumb || !big || reduced() || !big.animate) return;
    const a = thumb.getBoundingClientRect(), b = big.getBoundingClientRect();
    if (!b.width || !b.height) return;
    big.animate([
      { transform: `translate(${a.left - b.left}px,${a.top - b.top}px) scale(${a.width / b.width},${a.height / b.height})`, opacity: .6 },
      { transform: 'none', opacity: 1 },
    ], { duration: 320, easing: ease });
  }

  // ── Global search: the active result glides between rows (Spotlight) ──
  function placePaletteSel() {
    const box = document.querySelector('.cp-results');
    if (!box) return;
    const sel = box.querySelector(':scope > .cp-sel'), on = box.querySelector('.cp-row.active');
    if (!sel) return;
    if (!on) { sel.style.opacity = '0'; if (box.classList.contains('mi-live')) box.classList.remove('mi-live'); return; }
    sel.style.top = on.offsetTop + 'px';
    sel.style.height = on.offsetHeight + 'px';
    sel.style.opacity = '1';
    if (!box.classList.contains('mi-live')) box.classList.add('mi-live');
  }

  // ── Observe renders (debounced to one frame) ──
  let queued = false;
  // Glide/slider/palette positions are visible feedback, so they follow the render in the same frame.
  // Badge bumps and presence ripples only compare text/classes across all matching nodes; on big pages
  // (a 300-row project table is ~18k nodes) they ran inside the click's frame, so they now wait for idle.
  let lazyQueued = false;
  function lazyTick() { lazyQueued = false; scanBadges(); scanPresence(); }
  const idle = window.requestIdleCallback ? cb => requestIdleCallback(cb, { timeout: 400 }) : cb => setTimeout(cb, 120);
  function tick() {
    queued = false;
    scanSliders();
    placeGlide();
    navEdges(document.querySelector('.sidebar .nav-scroll'));
    placePaletteSel();
    if (!lazyQueued) { lazyQueued = true; idle(lazyTick); }
    onNavigated();
  }
  function schedule() { if (!queued) { queued = true; requestAnimationFrame(tick); } }

  function isChatScrollNoise(mutations) {
    if (!mutations || !mutations.length) return false;
    for (const m of mutations) {
      const t = m.target && (m.target.nodeType === 1 ? m.target : m.target.parentElement);
      if (!t || !t.closest) return false;
      if (!t.closest('.chat-area .messages, .chat-area .date-float, .chat-area .jump-latest')) return false;
    }
    return true;
  }

  function start() {
    const mo = new MutationObserver(muts => { if (!isChatScrollNoise(muts)) schedule(); });
    mo.observe(document.body, { subtree: true, childList: true, attributes: true, attributeFilter: ['class', 'aria-selected', 'aria-checked'], characterData: true });
    addEventListener('resize', schedule);
    document.addEventListener('pointerdown', onNavPress, true);
    document.addEventListener('mouseover', onOver, true);
    document.addEventListener('focusin', e => { const b = tipTarget(e.target); if (b && b.matches(':focus-visible')) { hideTip(); tipFor = b; showTip(b); } }, true);
    document.addEventListener('focusout', hideTip, true);
    document.addEventListener('mousedown', hideTip, true);
    document.addEventListener('scroll', hideTip, true);
    document.addEventListener('scroll', e => {
      const t = e.target;
      if (!t.classList || !t.classList.contains('nav-scroll')) return;
      navEdges(t);
      const active = t.querySelector('.nav-item.mi-tab-to') || t.querySelector('.nav-item.active');
      if (active) shapePanelCorner(active);
    }, true);
    document.addEventListener('click', onNavMore, true);
    document.addEventListener('click', onClick, true);
    schedule();
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start); else start();

  return { replay, registerDrop, unregisterDrop, pastePlaceholder, leave, leaveSelector, fly, countUp, flipPrepare, zoomFrom, reduced,
    pop: el => replay(el, 'mi-pop'), bump: el => replay(el, 'mi-bump'), shake: el => replay(el, 'mi-shake'), land: el => replay(el, 'mi-land'),
    saved: el => replay(el, 'mi-saved'), popSelector: sel => replay(document.querySelector(sel), 'mi-pop'), landSelector: sel => replay(document.querySelector(sel), 'mi-land') };
})();
