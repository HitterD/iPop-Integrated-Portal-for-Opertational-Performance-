// The minimized meeting window (MeetingFloatWindow.razor, mockup 04-07): drag, snap to the four corners,
// hide to an edge tab, keyboard moves, and the active speaker's video.
//
// Position: the window always rests in a corner of the "safe box" (under the top bar / status bar and page
// header, above the phone tab bar, inside the safe-area insets; CSS defines it through .mxf-probe) or as a
// 30 px tab on the left/right edge. The resting state { corner } or { peek: "l"|"r", y } is saved per browser
// and re-applied on resize/rotation, so the window can never end up off screen.
//
// Video: meeting-rooms.js owns the LiveKit room; floatTrack(identity, source) returns the track it already
// subscribed for the tiles. track.attach(video) only adds one more element to that same MediaStreamTrack: no
// new subscription, and adaptiveStream sizes the layer to what is visible. Two <video> elements crossfade so a
// new speaker replaces the old one without a black frame.
(function () {
  const KEY = 'ipop.meetingFloat.v1';
  const CORNERS = ['tl', 'tr', 'bl', 'br'];

  // ---------- pure geometry (unit-tested in tests/meeting-float.test.cjs) ----------
  const clamp = (v, lo, hi) => Math.max(lo, Math.min(hi, v));

  /// Top-left of a w x h window resting in `corner` of box b (left/top/right/bottom) with `gap` to its edges.
  /// A box smaller than the window keeps the window's top-left inside (the controls stay reachable).
  function cornerPos(b, w, h, gap, corner) {
    const x = corner[1] === 'l' ? b.left + gap : b.right - gap - w;
    const y = corner[0] === 't' ? b.top + gap : b.bottom - gap - h;
    return { x: Math.max(b.left, x), y: Math.max(b.top, Math.min(y, b.bottom - h)) };
  }

  /// The corner nearest to the window's centre.
  function nearestCorner(b, x, y, w, h) {
    const cx = x + w / 2, cy = y + h / 2;
    return (cy < (b.top + b.bottom) / 2 ? 't' : 'b') + (cx < (b.left + b.right) / 2 ? 'l' : 'r');
  }

  /// While dragging: free horizontally (a window pushed past an edge becomes the edge tab) but never over the
  /// top bar or the tab bar.
  function dragPos(b, w, h, x, y) {
    return { x: clamp(x, b.left - w * 0.6, b.right - w * 0.4), y: clamp(y, b.top, Math.max(b.top, b.bottom - h)) };
  }

  /// Where a drop lands: pushed a third of its width past the left/right edge = edge tab, else nearest corner.
  function dropState(b, w, h, x, y) {
    if (x < b.left - w / 3) return { peek: 'l', y: fraction(b, y + h / 2) };
    if (x + w > b.right + w / 3) return { peek: 'r', y: fraction(b, y + h / 2) };
    return { corner: nearestCorner(b, x, y, w, h) };
  }

  const fraction = (b, cy) => b.bottom > b.top ? clamp((cy - b.top) / (b.bottom - b.top), 0, 1) : 0.5;

  /// Edge tab position: flush with the screen edge (inside the safe-area inset), centred on y.
  function peekPos(b, tw, th, side, y) {
    const cy = b.top + clamp(y, 0, 1) * (b.bottom - b.top);
    return { x: side === 'l' ? b.left : b.right - tw, y: clamp(cy - th / 2, b.top, Math.max(b.top, b.bottom - th)) };
  }

  /// Arrow keys: move to the neighbouring corner; past the left/right side the window hides to that edge, and
  /// the opposite arrow brings it back.
  function keyState(s, key) {
    if (s.peek) {
      if ((s.peek === 'l' && key === 'ArrowRight') || (s.peek === 'r' && key === 'ArrowLeft'))
        return { corner: (s.y < 0.5 ? 't' : 'b') + s.peek };
      return s;
    }
    const v = s.corner[0], hz = s.corner[1];
    switch (key) {
      case 'ArrowUp': return { corner: 't' + hz };
      case 'ArrowDown': return { corner: 'b' + hz };
      case 'ArrowLeft': return hz === 'l' ? { peek: 'l', y: v === 't' ? 0 : 1 } : { corner: v + 'l' };
      case 'ArrowRight': return hz === 'r' ? { peek: 'r', y: v === 't' ? 0 : 1 } : { corner: v + 'r' };
      default: return s;
    }
  }

  /// A saved state is only trusted if it has the expected shape.
  function validState(s) {
    if (s && CORNERS.includes(s.corner)) return { corner: s.corner };
    if (s && (s.peek === 'l' || s.peek === 'r') && typeof s.y === 'number' && isFinite(s.y)) return { peek: s.peek, y: clamp(s.y, 0, 1) };
    return { corner: 'br' };
  }

  const api = { cornerPos, nearestCorner, dragPos, dropState, peekPos, keyState, validState };
  if (typeof module !== 'undefined' && module.exports) { module.exports = api; return; }

  // ---------- browser ----------
  const IGNORE = 'button:not(.pk):not(.grip)';
  const THRESHOLD = 5;
  const reduced = () => window.matchMedia('(prefers-reduced-motion: reduce)').matches;
  let el = null, probe = null, state = null, cleanup = [], suppressClick = false, video = null;
  let endDrag = null;       // releases the window listeners of a drag in progress
  // Where the window's video comes from: fn(identity, source) -> a track with attach(el) / detach(el), or null.
  // Meeting Rooms use meeting-rooms.js (the default); a minimized 1:1 call injects its own (webrtc-video.js).
  let trackSource = null;
  const defaultSource = (identity, source) => window.ipopRooms?.floatTrack?.(identity, source) || null;
  /// fn = null: back to the Meeting Room source. Returns the previous one.
  function setTrackSource(fn) { const prev = trackSource; trackSource = typeof fn === 'function' ? fn : null; return prev; }

  const load = () => { try { return validState(JSON.parse(localStorage.getItem(KEY))); } catch { return validState(null); } };
  const save = s => { try { localStorage.setItem(KEY, JSON.stringify(s)); } catch { /* private mode */ } };

  /// The safe box from .mxf-probe (CSS insets), tightened by the real top bar / tab bar when they show.
  function box() {
    const vw = document.documentElement.clientWidth || innerWidth, vh = innerHeight;
    const p = probe?.getBoundingClientRect();
    const b = p && p.width > 0 ? { left: p.left, top: p.top, right: p.right, bottom: p.bottom } : { left: 0, top: 0, right: vw, bottom: vh };
    const shown = n => n && n.getClientRects().length > 0 && getComputedStyle(n).display !== 'none' && getComputedStyle(n).visibility !== 'hidden';
    const top = document.querySelector('.topbar');
    if (shown(top)) b.top = Math.max(b.top, top.getBoundingClientRect().bottom);
    const tab = document.querySelector('.m-tabbar');
    if (shown(tab)) { const r = tab.getBoundingClientRect(); if (r.top > vh / 2) b.bottom = Math.min(b.bottom, r.top); }
    return b;
  }
  const gap = () => parseFloat(getComputedStyle(el).getPropertyValue('--mxf-gap')) || 16;

  function apply(s, animate) {
    if (!el) return;
    state = s;
    if (s.peek) el.dataset.peek = s.peek; else delete el.dataset.peek;
    el.classList.toggle('mxf-anim', !!animate && !reduced());
    const b = box(), w = el.offsetWidth, h = el.offsetHeight;   // layout size: the pop-in/drag scale must not count
    const p = s.peek ? peekPos(b, w, h, s.peek, s.y) : cornerPos(b, w, h, gap(), s.corner);
    el.style.left = Math.round(p.x) + 'px'; el.style.top = Math.round(p.y) + 'px';
  }

  function zones(b, w, h, hot) {
    let z = document.querySelector('.mx-snaps');
    if (!z) {
      z = document.createElement('div'); z.className = 'mx-snaps'; z.setAttribute('aria-hidden', 'true');
      const names = { tl: 'Top left', tr: 'Top right', bl: 'Bottom left', br: 'Bottom right' };
      z.innerHTML = CORNERS.map(c => `<div class="z" data-c="${c}">${names[c]}</div>`).join('') +
        '<div class="edge l"><span>Hide to edge</span></div><div class="edge r"><span>Hide to edge</span></div>';
      document.body.appendChild(z);
    }
    const g = gap();
    z.querySelectorAll('.z').forEach(n => {
      const p = cornerPos(b, w, h, g, n.dataset.c);
      Object.assign(n.style, { left: p.x + 'px', top: p.y + 'px', width: w + 'px', height: h + 'px' });
      n.classList.toggle('hot', n.dataset.c === hot);
      n.textContent = n.dataset.c === hot ? 'Release to snap here' : { tl: 'Top left', tr: 'Top right', bl: 'Bottom left', br: 'Bottom right' }[n.dataset.c];
    });
    z.querySelectorAll('.edge').forEach(n => { n.style.top = b.top + 'px'; n.style.bottom = (innerHeight - b.bottom) + 'px'; n.classList.toggle('hot', hot === 'peek-' + (n.classList.contains('l') ? 'l' : 'r')); });
  }
  const unzone = () => document.querySelector('.mx-snaps')?.remove();

  function onDown(e) {
    if (e.button !== 0 || e.target.closest(IGNORE)) return;
    const node = el;
    const start = { left: el.offsetLeft, top: el.offsetTop }, sx = e.clientX, sy = e.clientY;
    const wasPeek = !!state.peek;
    let dragging = false, b = null, w = 0, h = 0, last = null;
    const release = () => {
      removeEventListener('pointermove', move); removeEventListener('pointerup', up); removeEventListener('pointercancel', up);
      if (endDrag === release) endDrag = null;
    };
    const move = ev => {
      if (el !== node) { release(); return; }        // the window went away mid-drag (left the meeting)
      if (!dragging) {
        if (Math.hypot(ev.clientX - sx, ev.clientY - sy) < THRESHOLD) return;
        dragging = true;
        if (wasPeek) { delete el.dataset.peek; }       // pulled out of the edge: back to full size under the finger
        el.classList.remove('mxf-anim'); el.dataset.drag = '1';
        b = box(); w = el.offsetWidth; h = el.offsetHeight;
        try { el.setPointerCapture(e.pointerId); } catch { /* already released */ }
      }
      ev.preventDefault();
      const x0 = wasPeek ? ev.clientX - w / 2 : start.left + ev.clientX - sx;
      const y0 = wasPeek ? ev.clientY - h / 2 : start.top + ev.clientY - sy;
      const p = dragPos(b, w, h, x0, y0);
      el.style.left = p.x + 'px'; el.style.top = p.y + 'px';
      last = dropState(b, w, h, p.x, p.y);
      zones(b, w, h, last.peek ? 'peek-' + last.peek : last.corner);
    };
    const up = () => {
      release();
      if (!dragging || el !== node) return;
      delete el.dataset.drag; unzone();
      suppressClick = true; setTimeout(() => { suppressClick = false; }, 0);
      const s = last || state; save(s); apply(s, true);
    };
    endDrag?.(); endDrag = release;
    addEventListener('pointermove', move, { passive: false }); addEventListener('pointerup', up); addEventListener('pointercancel', up);
  }

  function onClick(e) {
    if (suppressClick) { e.stopPropagation(); e.preventDefault(); suppressClick = false; return; }
    if (state.peek && e.target.closest('.pk')) {
      const s = { corner: (state.y < 0.5 ? 't' : 'b') + state.peek };
      save(s); apply(s, true);
      el.querySelector('.fx')?.focus({ preventScroll: true });
    }
  }

  function onKey(e) {
    if (!e.target.closest('.grip, .pk') || !/^Arrow(Up|Down|Left|Right)$/.test(e.key)) return;
    e.preventDefault();
    const s = keyState(state, e.key);
    save(s); apply(s, true);
    (el.querySelector(s.peek ? '.pk' : '.grip'))?.focus({ preventScroll: true });
  }

  let resizeTimer = 0;
  const onResize = () => { clearTimeout(resizeTimer); resizeTimer = setTimeout(() => apply(state, false), 60); };

  /// focus: true when the user pressed Minimize (keyboard users land on "Back to meeting"); never steal focus otherwise.
  function attach(node, focus) {
    detach();
    el = node; if (!el) return;
    probe = document.createElement('div'); probe.className = 'mxf-probe'; probe.setAttribute('aria-hidden', 'true');
    document.body.appendChild(probe);
    el.addEventListener('pointerdown', onDown);
    el.addEventListener('click', onClick, true);
    el.addEventListener('keydown', onKey);
    addEventListener('resize', onResize);
    screen.orientation?.addEventListener?.('change', onResize);
    cleanup = [() => removeEventListener('resize', onResize), () => screen.orientation?.removeEventListener?.('change', onResize)];
    apply(load(), false);
    requestAnimationFrame(() => apply(state, false));   // fonts/layout settled: measure again
    if (focus) el.querySelector(state.peek ? '.pk' : '.fx')?.focus({ preventScroll: true });
  }

  function detach() {
    endDrag?.(); endDrag = null;
    cleanup.forEach(f => f()); cleanup = []; unzone();
    probe?.remove(); probe = null;
    clearVideo();
    el = null;
  }

  // ---------- video ----------
  function clearVideo() {
    if (video) { video.slots.forEach(s => { try { s.track?.detach(s.el); } catch { } s.el.srcObject = null; s.track = null; }); }
    video = null;
  }

  function show(identity, source, isLocal) {
    if (!el) return;
    if (!video) {
      const els = [...el.querySelectorAll('video.mxf-v')];
      if (els.length < 2) return;
      video = { slots: els.map(v => ({ el: v, track: null })), on: 0, identity: null, source: null };
    }
    video.identity = identity; video.source = source;
    el.toggleAttribute('data-mirror', !!isLocal && source === 'camera');
    refresh();
  }

  /// Called by meeting-rooms.js after every render: tracks come and go (subscribe, mute, unpublish).
  function refresh() {
    if (!el || !video) return;
    const track = video.source ? (trackSource || defaultSource)(video.identity, video.source) || null : null;
    const cur = video.slots[video.on];
    if (cur.track === track) return;
    if (!track) {                       // no video: Blazor shows the initials; free the elements
      video.slots.forEach(s => { try { s.track?.detach(s.el); } catch { } s.el.srcObject = null; s.track = null; s.el.classList.remove('on'); });
      return;
    }
    const next = video.slots[1 - video.on];
    if (next.track === track) return;   // already loading into the hidden slot
    try { next.track?.detach(next.el); } catch { }
    next.track = track; track.attach(next.el);
    let done = false;
    const swap = () => {
      if (done || !video || next.track !== track) return;
      done = true;
      next.el.classList.add('on'); cur.el.classList.remove('on');
      video.on = 1 - video.on;
      const old = cur.track; cur.track = null;
      setTimeout(() => { if (cur.track === null) { try { old?.detach(cur.el); } catch { } cur.el.srcObject = null; } }, reduced() ? 0 : 260);
    };
    if (next.el.readyState >= 2) swap();
    else { next.el.addEventListener('loadeddata', swap, { once: true }); setTimeout(swap, 900); }
  }

  window.ipopMeetingFloat = { attach, detach, show, refresh, setTrackSource, ...api };
})();
