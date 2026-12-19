// webrtc-share.js: screen share in 1:1 calls (mockup call-video-share 06-09). The screen rides the second video slot that
// webrtc-video.js negotiated with the call (sender.replaceTrack: no renegotiation); this file opens the screen, tunes the
// sender for sharp text, and drives the viewer's pinch-zoom on phones and full screen on desktop.
//   support()        'yes' | 'native' (the Android app: no screen capture in its WebView) | 'no' (phone browsers, iOS)
//   start() / stop() { ok, code?, message? }; 'cancelled' = the person closed the browser's picker (no error shown)
//   tune(sender)     1080p, 15 fps max, 2.5 Mbps, keep resolution when bandwidth drops (architecture.md section 5)
//   zoom(root)       pinch / drag / double-tap on [data-share-pan] inside root, mini-map + label kept in sync
//   fullscreen(el)   toggles the element full screen (Esc leaves, as browsers do)
// No device audio is captured in v1.
(function () {
  // ---------- pure helpers (unit-tested in tests/webrtc-share.test.cjs) ----------
  // Same numbers as the Meeting Room share preset (meeting-rooms.js setShare) but 15 fps: text over motion.
  const SCREEN = { width: 1920, height: 1080, fps: 15, maxBitrate: 2500000 };

  function displayConstraints() {
    return {
      video: { width: { ideal: SCREEN.width, max: SCREEN.width }, height: { ideal: SCREEN.height, max: SCREEN.height }, frameRate: { ideal: SCREEN.fps, max: SCREEN.fps } },
      audio: false, systemAudio: 'exclude', selfBrowserSurface: 'exclude', surfaceSwitching: 'include',
    };
  }

  /// Sender parameters for a screen: every encoding capped, resolution kept when the link is tight.
  /// bitrate: webrtc-quality.js lowers it on mobile data (1.2 Mbps); the resolution is kept either way.
  function tuneParams(params, bitrate) {
    const enc = params && Array.isArray(params.encodings) && params.encodings.length ? params.encodings : [{}];
    const bps = bitrate || SCREEN.maxBitrate;
    return { ...(params || {}), encodings: enc.map(e => ({ ...e, maxBitrate: bps, maxFramerate: SCREEN.fps })), degradationPreference: 'maintain-resolution' };
  }

  /// Keyboard zoom / move for the shared screen (+ / - zoom around the middle, arrows move 40 px, 0 fits). null = not ours.
  function keyView(v, key, w, h) {
    const zoomAt = s => { const cx = w / 2, cy = h / 2; return clampPan(s, cx - (cx - v.x) * s / v.scale, cy - (cy - v.y) * s / v.scale, w, h); };
    switch (key) {
      case '+': case '=': return zoomAt(v.scale * 1.25);
      case '-': case '_': return zoomAt(v.scale / 1.25);
      case '0': return { scale: 1, x: 0, y: 0 };
      case 'ArrowLeft': return clampPan(v.scale, v.x + 40, v.y, w, h);
      case 'ArrowRight': return clampPan(v.scale, v.x - 40, v.y, w, h);
      case 'ArrowUp': return clampPan(v.scale, v.x, v.y + 40, w, h);
      case 'ArrowDown': return clampPan(v.scale, v.x, v.y - 40, w, h);
      default: return null;
    }
  }

  /// Can this browser share? Phones and tablets cannot (Chrome Android has no getDisplayMedia; iOS only from version 27 and
  /// not in an installed web app), so a touch-first device is treated as "no" even when the API exists.
  function support(env) {
    if (env.native) return 'native';
    if (!env.getDisplayMedia) return 'no';
    if (env.mobile || env.coarse) return 'no';
    return 'yes';
  }

  /// A pinch / drag result kept inside the picture: scale 1..4, the scaled picture always covers the box (origin top-left).
  function clampPan(scale, x, y, w, h) {
    const s = Math.min(4, Math.max(1, scale || 1));
    return { scale: s, x: Math.min(0, Math.max(w - w * s, x)), y: Math.min(0, Math.max(h - h * s, y)) };
  }

  /// The visible part as percentages of the whole picture (the mini-map's yellow box).
  function miniRect(v, w, h) {
    const p = n => Math.round(n * 1000) / 10 + 0;   // + 0: never -0
    return { left: p(-v.x / (w * v.scale)), top: p(-v.y / (h * v.scale)), width: p(1 / v.scale), height: p(1 / v.scale) };
  }

  if (typeof module !== 'undefined' && typeof window === 'undefined') {
    module.exports = { SCREEN, displayConstraints, tuneParams, support, clampPan, miniRect, keyView };
    return;
  }

  const video = () => window.ipopCallVideo;

  function env() {
    const md = navigator.mediaDevices;
    let coarse = false;
    try { coarse = window.matchMedia('(pointer: coarse)').matches && !window.matchMedia('(any-pointer: fine)').matches; } catch { }
    const ua = navigator.userAgent || '';
    return {
      native: !!window.iPopAndroid,
      getDisplayMedia: !!(md && md.getDisplayMedia),
      mobile: !!(navigator.userAgentData && navigator.userAgentData.mobile) || /Android|iPhone|iPad|iPod|Mobile/i.test(ua),
      coarse,
    };
  }

  /// winsTies: this side keeps sharing when both sides start at the same moment (.NET: the smaller user id).
  async function start(winsTies) {
    const v = video();
    if (v && v.setShareRank) v.setShareRank(!!winsTies);
    if (!v || !v.state().canVideo) return { ok: false, code: 'unsupported', message: 'This person needs to update iPop.' };
    if (support(env()) !== 'yes') return { ok: false, code: 'unsupported', message: null };
    if (v.screenTrack()) return { ok: true };
    const epoch = v.shareEpoch();
    let stream;
    try { stream = await navigator.mediaDevices.getDisplayMedia(displayConstraints()); }
    catch (e) {
      // Closing the picker (or "Cancel") is a choice, not an error.
      if (e && (e.name === 'NotAllowedError' || e.name === 'AbortError')) return { ok: false, code: 'cancelled', message: null };
      return { ok: false, code: 'error', message: 'Couldn\'t share your screen: ' + ((e && e.message) || 'unknown error') };
    }
    const track = stream.getVideoTracks()[0];
    stream.getAudioTracks().forEach(t => t.stop());   // v1: no device audio
    if (!track) return { ok: false, code: 'error', message: 'Couldn\'t share your screen.' };
    if (epoch !== v.shareEpoch() || !v.state().canVideo) {   // hung up, or the other side started sharing, while the picker was open
      track.stop();
      return { ok: false, code: 'ended', message: null };
    }
    track.contentHint = 'detail';
    // The browser's own "Stop sharing" bar (or the shared window closing) ends the track: the call follows.
    track.addEventListener('ended', () => { v.clearScreen(track); });
    await v.setScreen(track);
    return { ok: true };
  }

  async function stop() {
    const v = video();
    if (v) await v.clearScreen();
    return { ok: true };
  }

  async function tune(sender) {
    if (!sender || !sender.getParameters || !sender.setParameters) return;
    const q = window.ipopCallQuality;
    const tuned = tuneParams(sender.getParameters(), q && q.screenBitrate ? q.screenBitrate() : SCREEN.maxBitrate);
    try { await sender.setParameters(tuned); }
    catch {
      // Older engines refuse degradationPreference on the sender: keep the caps without it.
      try { delete tuned.degradationPreference; await sender.setParameters(tuned); } catch { }
    }
  }

  // ---------- viewer: pinch-zoom (phone) ----------
  const zoomed = new WeakMap();   // pan element -> cleanup
  function zoom(root) {
    const pan = root && root.querySelector('[data-share-pan]');
    if (!pan || zoomed.has(pan)) return;
    const pic = pan.querySelector('video');
    const label = root.querySelector('[data-share-zoom]');
    const say = root.querySelector('[data-share-say]');   // the screen-reader line: only when a gesture or key ends
    const mini = root.querySelector('[data-share-mini] i');
    let view = { scale: 1, x: 0, y: 0 };
    const pts = new Map();
    let pinch = null, drag = null, lastTap = 0;

    function apply() {
      const r = pan.getBoundingClientRect();
      view = clampPan(view.scale, view.x, view.y, r.width, r.height);
      if (pic) { pic.style.transformOrigin = '0 0'; pic.style.transform = view.scale > 1 ? `translate(${view.x}px, ${view.y}px) scale(${view.scale})` : ''; }
      pan.classList.toggle('zoomed', view.scale > 1);
      const text = view.scale > 1 ? `${view.scale.toFixed(1)}× · Double-tap to fit` : 'Pinch to zoom';
      if (label && label.textContent !== text) label.textContent = text;
      if (mini) { const m = miniRect(view, r.width, r.height); Object.assign(mini.style, { left: m.left + '%', top: m.top + '%', width: m.width + '%', height: m.height + '%' }); }
      root.classList.toggle('vx-zoomed', view.scale > 1);
    }
    const dist = () => { const [a, b] = [...pts.values()]; return Math.hypot(a.x - b.x, a.y - b.y) || 1; };
    const mid = () => { const [a, b] = [...pts.values()]; return { x: (a.x + b.x) / 2, y: (a.y + b.y) / 2 }; };

    pan.addEventListener('pointerdown', e => {
      pan.setPointerCapture && pan.setPointerCapture(e.pointerId);
      pts.set(e.pointerId, { x: e.clientX, y: e.clientY });
      if (pts.size === 2) { pinch = { d: dist(), m: mid(), v: { ...view } }; drag = null; }
      else if (pts.size === 1) drag = { x: e.clientX, y: e.clientY, v: { ...view } };
    });
    pan.addEventListener('pointermove', e => {
      if (!pts.has(e.pointerId)) return;
      pts.set(e.pointerId, { x: e.clientX, y: e.clientY });
      const r = pan.getBoundingClientRect();
      if (pinch && pts.size === 2) {
        const s = Math.min(4, Math.max(1, pinch.v.scale * dist() / pinch.d));
        const cx = pinch.m.x - r.left, cy = pinch.m.y - r.top;   // keep the point between the fingers in place
        view = { scale: s, x: cx - (cx - pinch.v.x) * s / pinch.v.scale, y: cy - (cy - pinch.v.y) * s / pinch.v.scale };
        apply();
      } else if (drag && view.scale > 1) {
        view = { scale: view.scale, x: drag.v.x + e.clientX - drag.x, y: drag.v.y + e.clientY - drag.y };
        apply();
      }
    });
    const announce = () => { if (say) say.textContent = view.scale > 1 ? `Zoomed ${view.scale.toFixed(1)} times` : 'Fit to screen'; };
    const up = e => {
      const was = view.scale;
      pts.delete(e.pointerId);
      if (pts.size === 0 && view.scale !== was) announce();
      if (pts.size < 2) pinch = null;
      if (pts.size === 0) {
        const moved = drag && Math.hypot(e.clientX - drag.x, e.clientY - drag.y) > 10;
        drag = null;
        if (!moved && e.type === 'pointerup') {
          const now = Date.now();
          if (now - lastTap < 320) {   // double-tap: back to fit, or 2.4x around the tapped point
            const r = pan.getBoundingClientRect(), cx = e.clientX - r.left, cy = e.clientY - r.top;
            view = view.scale > 1 ? { scale: 1, x: 0, y: 0 } : { scale: 2.4, x: cx - cx * 2.4, y: cy - cy * 2.4 };
            apply(); announce(); lastTap = 0;
          }
          else lastTap = now;
        }
      }
    };
    pan.addEventListener('pointerup', up);
    pan.addEventListener('pointercancel', up);
    pan.addEventListener('keydown', e => {
      const r = pan.getBoundingClientRect();
      const next = keyView(view, e.key, r.width, r.height);
      if (!next) return;
      e.preventDefault();
      view = next; apply(); announce();
    });
    const onResize = () => { if (pan.isConnected) apply(); else unzoom(root); };   // rotation: stay inside the new box
    window.addEventListener('resize', onResize);
    zoomed.set(pan, () => window.removeEventListener('resize', onResize));
    apply();
  }

  /// The share stage went away: drop its window listener.
  function unzoom(root) {
    const pan = root && root.querySelector && root.querySelector('[data-share-pan]');
    const done = pan && zoomed.get(pan);
    if (done) { done(); zoomed.delete(pan); }
  }

  // ---------- viewer: full screen (desktop) ----------
  async function fullscreen(el) {
    try {
      if (document.fullscreenElement) { await document.exitFullscreen(); return false; }
      if (el && el.requestFullscreen) { await el.requestFullscreen(); return true; }
    } catch { }
    return false;
  }

  window.ipopCallShare = { support: () => support(env()), start, stop, tune, zoom, unzoom, fullscreen };
})();
