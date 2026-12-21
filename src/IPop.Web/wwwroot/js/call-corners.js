// My own camera on the full 1:1 video screen (CallVideoStage Full, mockup call-video-ui-polish A2): drag it and it snaps
// to the nearest of the four corners of the stage (top corners under the top bar, bottom corners above the button row:
// CSS places it from [data-corner]); arrow keys move it to the neighbouring corner. The corner is saved per browser.
// Blazor never renders a style or data-corner on the tile, so this script owns both. ipopCallScreen (bottom) is the
// screen's focus handling.
(function () {
  const KEY = 'ipop.call.selfCorner.v1';
  const CORNERS = ['tl', 'tr', 'bl', 'br'];
  const MOVE = 4;   // px before a press becomes a drag (a click on Flip stays a click)

  // ---------- pure (tests/call-corners.test.cjs) ----------
  /// The corner whose quarter of box b holds the point (cx, cy).
  const nearest = (b, cx, cy) => (cy < (b.top + b.bottom) / 2 ? 't' : 'b') + (cx < (b.left + b.right) / 2 ? 'l' : 'r');
  /// Arrow keys: Left/Right change the side, Up/Down the row; anything else keeps the corner.
  function keyCorner(c, key) {
    if (key === 'ArrowLeft') return c[0] + 'l';
    if (key === 'ArrowRight') return c[0] + 'r';
    if (key === 'ArrowUp') return 't' + c[1];
    if (key === 'ArrowDown') return 'b' + c[1];
    return c;
  }
  const valid = c => CORNERS.includes(c);
  const NAMES = { tl: 'top left', tr: 'top right', bl: 'bottom left', br: 'bottom right' };
  const SHARE_KEY = 'ipop.call.shareCorner.v1';
  const api = { nearest, keyCorner, valid, KEY, SHARE_KEY };
  if (typeof module !== 'undefined' && module.exports) { module.exports = api; return; }

  // ---------- DOM ----------
  // One movable thing at a time: my view on the camera screen, or the camera group on a shared screen (its own
  // saved corner: opts { key, def, what }). detach(node) only lets go of that node, so a stage that goes away after
  // the next one attached cannot undo it.
  let el = null, off = null, key = KEY, what = 'Your view';
  const load = def => { try { const c = localStorage.getItem(key); return valid(c) ? c : def; } catch { return def; } };
  function place(c, save) {
    el.dataset.corner = c;
    el.title = what + ': ' + NAMES[c];
    if (save) { try { localStorage.setItem(key, c); } catch { /* private mode */ } }
  }

  function attach(node, opts) {
    detach();
    if (!node) return;
    el = node;
    key = (opts && opts.key) || KEY;
    what = (opts && opts.what) || 'Your view';
    place(load((opts && opts.def) || 'br'), false);
    let drag = null;
    const onDown = e => {
      if (e.button !== 0 || e.target.closest('button')) return;
      const r = el.getBoundingClientRect();
      drag = { id: e.pointerId, sx: e.clientX, sy: e.clientY, dx: e.clientX - r.left, dy: e.clientY - r.top, on: false, zones: [] };
    };
    const onMove = e => {
      if (!drag || e.pointerId !== drag.id) return;
      if (!drag.on) {
        if (Math.abs(e.clientX - drag.sx) + Math.abs(e.clientY - drag.sy) < MOVE) return;
        drag.on = true;
        el.setPointerCapture(e.pointerId);
        el.classList.add('is-drag');
        for (const c of CORNERS) { const z = document.createElement('span'); z.className = 'vx-snap s-' + c; z.setAttribute('aria-hidden', 'true'); el.parentElement.appendChild(z); drag.zones.push(z); }
      }
      const p = el.parentElement.getBoundingClientRect(), w = el.offsetWidth, h = el.offsetHeight;
      const x = Math.max(0, Math.min(p.width - w, e.clientX - p.left - drag.dx));
      const y = Math.max(0, Math.min(p.height - h, e.clientY - p.top - drag.dy));
      Object.assign(el.style, { left: x + 'px', top: y + 'px', right: 'auto', bottom: 'auto' });
      const hot = nearest({ left: 0, top: 0, right: p.width, bottom: p.height }, x + w / 2, y + h / 2);
      drag.zones.forEach(z => z.classList.toggle('hot', z.classList.contains('s-' + hot)));
      drag.hot = hot;
    };
    const onUp = e => {
      if (!drag || e.pointerId !== drag.id) return;
      const d = drag; drag = null;
      if (!d.on) return;
      d.zones.forEach(z => z.remove());
      el.classList.remove('is-drag');
      el.removeAttribute('style');
      place(d.hot || el.dataset.corner, true);
    };
    const onKey = e => {
      if (e.target !== el) return;
      const c = keyCorner(el.dataset.corner, e.key);
      if (c === el.dataset.corner) return;
      e.preventDefault();
      place(c, true);
    };
    el.addEventListener('pointerdown', onDown);
    el.addEventListener('pointermove', onMove);
    el.addEventListener('pointerup', onUp);
    el.addEventListener('pointercancel', onUp);
    el.addEventListener('keydown', onKey);
    off = () => {
      el.removeEventListener('pointerdown', onDown);
      el.removeEventListener('pointermove', onMove);
      el.removeEventListener('pointerup', onUp);
      el.removeEventListener('pointercancel', onUp);
      el.removeEventListener('keydown', onKey);
    };
  }

  function detach(node) {
    if (node && node !== el) return;
    // The stage that held focus (the camera group, my view) is going away while the screen stays (their share
    // stopped / started): keep focus in the screen instead of dropping it on <body>.
    if (node) setTimeout(() => {
      const at = document.activeElement, s = document.querySelector('.callx-window.vx-full');
      if (s && (!at || at === document.body || !document.contains(at))) s.focus({ preventScroll: true });
    }, 0);
    if (off) off();
    off = null; el = null;
  }

  window.ipopCallCorners = { attach, detach, ...api };

  // ---------- the full screen itself (CallVideoScreen): aria-modal focus handling ----------
  // trap(root): remember the focused element, mark <body> (vx-full-open: the toast offset without :has), move focus in,
  // and wrap Tab / Shift+Tab inside the screen (it covers the app). release(): undo, leave browser full screen, and
  // focus what comes next once Blazor has drawn it: the floating window's "Back to call", the small card's first
  // control, else the element focused before the screen opened.
  const FOCUSABLE = 'button:not([disabled]), [href], input:not([disabled]), select, textarea, [tabindex]:not([tabindex="-1"])';
  let screen = null, opener = null, onTab = null;
  const visible = e => e.getClientRects().length > 0 && getComputedStyle(e).visibility !== 'hidden';

  function trap(root) {
    release(true);
    if (!root) return;
    screen = root;
    opener = document.activeElement && document.activeElement !== document.body ? document.activeElement : null;
    document.body.classList.add('vx-full-open');
    onTab = e => {
      if (e.key !== 'Tab') return;
      const list = [...screen.querySelectorAll(FOCUSABLE)].filter(visible);
      if (!list.length) { e.preventDefault(); return; }
      const first = list[0], last = list[list.length - 1], at = document.activeElement;
      if (e.shiftKey && (at === first || at === screen || !screen.contains(at))) { e.preventDefault(); last.focus(); }
      else if (!e.shiftKey && (at === last || !screen.contains(at))) { e.preventDefault(); first.focus(); }
    };
    document.addEventListener('keydown', onTab, true);
    root.focus({ preventScroll: true });
  }

  function release(quiet) {
    if (onTab) document.removeEventListener('keydown', onTab, true);
    const had = !!screen, back = opener;
    onTab = null; screen = null; opener = null;
    document.body.classList.remove('vx-full-open');
    const f = document.fullscreenElement;
    if (f && f.classList.contains('vx-full')) document.exitFullscreen().catch(() => { });
    if (quiet || !had) return;
    let tries = 0;
    const next = () => {
      const at = document.activeElement;
      if (at && at !== document.body && document.contains(at)) return;   // something already took focus
      const t = document.querySelector('.mx-float.vx-call-float .fx') || document.querySelector('.callx-window .callx-controls .callx-ctrl')
        || (back && back.isConnected ? back : null);
      if (t) t.focus({ preventScroll: true });
      else if (++tries < 10) setTimeout(next, 50);
    };
    setTimeout(next, 0);
  }

  window.ipopCallScreen = { trap, release };
})();
