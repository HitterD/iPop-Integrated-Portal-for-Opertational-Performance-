// How the other person's camera sits on the full-screen 1:1 video call (CallVideoStage Full, owner decision 2026-12-22,
// mockup reports/call-video-blur-mockup; the owner's final answers win over the mockup where they differ):
//  - a received picture that would be stretched more than 2x (device pixels) is NOT pulled over the whole screen: it
//    becomes a box in the middle, sharp, on a blurred copy of the same picture (cheap: a tiny canvas, see below);
//  - 4:3 and portrait pictures are never cut: they are always a whole box; a 16:9 picture that is sharp enough keeps
//    filling the screen (cover, at most 12% cut off) like before;
//  - the box always sits BETWEEN the top bar and the button bar (it is never covered by them); a filling picture still
//    runs edge to edge under the glass bars, as the full-screen design always did;
//  - sizes follow the received resolution with a dead band + dwell (grow after 4 s, shrink after 1.5 s, fill <-> box
//    with two thresholds), so a flickering link never makes the picture jump back and forth; changes are eased 0.45 s;
//  - "Low video quality" chip while the box is shown because the resolution really is low (short side < 540), never
//    just because the picture is portrait or 4:3;
//  - the blurred background falls back to a plain dark one on a struggling device (dropped frames, slow drawing,
//    prefers-reduced-transparency, no canvas); it comes back after 30 s of calm, at most twice per call.
// Everything is a pure function below (tests/call-fit.test.cjs); the DOM part only measures, calls them and writes
// style / data-* on elements Blazor never renders attributes for (so a re-render cannot undo it). Without this script
// the stage looks as before (video cover, edge to edge). Screen share never goes through here.
(function () {
  const FIT = {
    R_MAX: 2,          // a video pixel is never stretched over more than 2 device pixels while it is a box
    ENTER: 2.3,        // fill -> box when the factor needed to fill stays above this for ENTER_MS
    EXIT: 2,           // box -> fill when the factor needed to fill is this or lower
    ENTER_MS: 3000,
    GROW_MS: 4000,     // a bigger received picture must hold this long before the box grows
    SHRINK_MS: 1500,   // a smaller one is followed quickly (a soft picture would last too long otherwise)
    DEAD: 0.08,        // changes under 8% of the received size are ignored
    CROP_MAX: 0.12,    // fill (cut) only when at most 12% of the picture would be cut off
    LOW_SHORT: 540,    // short side under this = "Low video quality"
    WINDOW_MS: 3000,   // the received size is the median of the last 3 s
    HEAVY_DROP: 0.15, HEAVY_COST_MS: 8, HEAVY_SECONDS: 5, CALM_MS: 30000, MAX_FALLBACKS: 2,
  };

  // ---------- pure rules (tests/call-fit.test.cjs); all sizes in DEVICE pixels ----------

  /// Middle sample by area (the last 3 s of received sizes); null when empty.
  function median(samples) {
    if (!samples || !samples.length) return null;
    const s = samples.slice().sort((a, b) => a.w * a.h - b.w * b.h);
    const m = s[Math.floor(s.length / 2)];
    return { w: m.w, h: m.h };
  }

  /// Fraction of the picture a fill (cover) of stage W x H would cut off.
  function crop(W, H, w, h) { const a = W / H, v = w / h; return 1 - Math.min(a, v) / Math.max(a, v); }
  function isCover(W, H, w, h) { return crop(W, H, w, h) <= FIT.CROP_MAX; }

  /// k: how many screen pixels one video pixel is stretched over to FILL the stage (cover when the shape allows it,
  /// else to fit it whole).
  function kFill(W, H, w, h) { return isCover(W, H, w, h) ? Math.max(W / w, H / h) : Math.min(W / w, H / h); }

  /// Fill <-> box with two thresholds. st = { mode: 'fill'|'box'|null, since }. A picture that cannot be cut
  /// (portrait, 4:3) is always a box. The very first answer has no dwell.
  function nextMode(st, W, H, w, h, now) {
    if (!isCover(W, H, w, h)) return { mode: 'box', since: null };
    const k = kFill(W, H, w, h);
    if (!st || !st.mode) return { mode: k <= FIT.EXIT ? 'fill' : 'box', since: null };
    if (st.mode === 'box') return { mode: k <= FIT.EXIT ? 'fill' : 'box', since: null };
    if (k <= FIT.ENTER) return { mode: 'fill', since: null };
    const since = st.since == null ? now : st.since;
    return now - since >= FIT.ENTER_MS ? { mode: 'box', since: null } : { mode: 'fill', since };
  }

  /// The received size the box follows: a change outside the dead band must hold (4 s bigger, 1.5 s smaller).
  /// st = { used: {w,h}|null, pend: {dir, since}|null }; cand = the median of the last 3 s.
  function settle(st, cand, now) {
    if (!cand) return st || { used: null, pend: null };
    if (!st || !st.used) return { used: cand, pend: null };
    const u = st.used;
    if (Math.abs(cand.w / u.w - 1) <= FIT.DEAD && Math.abs(cand.h / u.h - 1) <= FIT.DEAD) return { used: u, pend: null };
    const dir = cand.w * cand.h > u.w * u.h ? 'up' : 'down';
    const pend = st.pend && st.pend.dir === dir ? st.pend : { dir, since: now };
    return now - pend.since >= (dir === 'up' ? FIT.GROW_MS : FIT.SHRINK_MS) ? { used: cand, pend: null } : { used: u, pend };
  }

  /// Where the picture goes. ins = { top, bottom }: the room kept clear for the top bar and the button bar.
  /// 'fill' (only when the shape allows) = the whole stage; otherwise a box of at most R_MAX x its own size, whole
  /// (never cut), centred between the bars. The box never goes under a bar.
  function layout(W, H, w, h, mode, ins) {
    if (mode === 'fill' && isCover(W, H, w, h)) return { full: true, x: 0, y: 0, w: W, h: H, k: kFill(W, H, w, h) };
    const t = Math.max(0, (ins && ins.top) || 0), b = Math.max(0, (ins && ins.bottom) || 0);
    const Hs = Math.max(1, H - t - b);
    const k = Math.min(FIT.R_MAX, W / w, Hs / h);
    const bw = Math.max(1, Math.round(w * k)), bh = Math.max(1, Math.round(h * k));
    return { full: false, x: Math.round((W - bw) / 2), y: Math.round(t + (Hs - bh) / 2), w: bw, h: bh, k };
  }

  /// The chip: the box is shown AND the received picture really is low resolution (not because of its shape).
  function isLow(used, full) { return !!used && !full && Math.min(used.w, used.h) < FIT.LOW_SHORT; }

  /// Draw rectangle that COVERS a cw x ch canvas with a w x h picture (no bars: the blur reaches every edge).
  function coverRect(cw, ch, w, h) {
    const s = Math.max(cw / w, ch / h), dw = w * s, dh = h * s;
    return { x: (cw - dw) / 2, y: (ch - dh) / 2, w: dw, h: dh };
  }

  /// Blur <-> plain dark background. st = { tier, badSince, calmSince, falls }; s = { drop (0..1), cost (ms), reduced (bool) }.
  /// Down once the device has been bad for HEAVY_SECONDS of CLOCK time (now - badSince, so it does not matter how often
  /// this is called: ticks, resize events); back only after CALM_MS without a bad moment, at most twice per call.
  function nextTier(st, s, now) {
    st = st || { tier: 'blur', badSince: null, calmSince: null, falls: 0 };
    if (s.reduced) return { tier: 'dark', badSince: null, calmSince: now, falls: st.falls, locked: true };
    const bad = s.drop > FIT.HEAVY_DROP || s.cost > FIT.HEAVY_COST_MS;
    if (st.tier === 'blur') {
      if (!bad) return st.badSince == null ? st : { ...st, badSince: null };
      const since = st.badSince == null ? now : st.badSince;
      return now - since >= FIT.HEAVY_SECONDS * 1000 ? { tier: 'dark', badSince: null, calmSince: now, falls: st.falls + 1 } : { ...st, badSince: since };
    }
    if (st.locked) return { ...st, locked: false, calmSince: now };
    if (bad) return { ...st, calmSince: now };
    if (st.falls < FIT.MAX_FALLBACKS && now - (st.calmSince == null ? now : st.calmSince) >= FIT.CALM_MS) return { tier: 'blur', badSince: null, calmSince: null, falls: st.falls };
    return st;
  }

  const api = { FIT, median, crop, isCover, kFill, nextMode, settle, layout, isLow, coverRect, nextTier };
  if (typeof module !== 'undefined' && typeof window === 'undefined') { module.exports = api; return; }

  // ---------- DOM ----------
  const TICK_MS = 500, DRAW_MS = 200, CANVAS_H = 36, GAP_PX = 10;
  let root = null, timer = 0, drawTimer = 0, ro = null;
  let sizes = [], size = { used: null, pend: null }, mode = { mode: null, since: null }, tier = null;
  let last = null, prevQ = null, lastDrop = 0, cost = 0, lastWH = '', ctx = null, drawn = false, snapTimer = 0;

  const reduced = () => { try { return !!window.matchMedia && window.matchMedia('(prefers-reduced-transparency: reduce)').matches; } catch { return false; } };
  const els = () => {
    const remote = root && root.querySelector('.vx-remote');
    const video = remote && remote.querySelector('video[data-call-video="remote-camera"]');
    const win = root && root.closest('.callx-window');
    return { remote, video, chip: win && win.querySelector('[data-fit-chip]'), canvas: remote && remote.querySelector('canvas.vx-fitbg'), top: win && win.querySelector('.vx-top'), banner: win && win.querySelector('.vx-banner'), controls: win && win.querySelector('.callx-controls') };
  };

  function reset(e) {
    sizes = []; size = { used: null, pend: null }; mode = { mode: null, since: null }; last = null; prevQ = null; lastDrop = 0; lastWH = ''; drawn = false;
    if (e && e.remote) { delete e.remote.dataset.fit; delete e.remote.dataset.bg; delete e.remote.dataset.snap; }
    if (e && e.video) ['left', 'top', 'width', 'height'].forEach(p => e.video.style.removeProperty(p));
    if (e && e.chip) e.chip.hidden = true;
  }

  function insets(e, rect) {
    // the top bar and, while I share my screen, the "You are sharing" banner under it
    const bottoms = [e.top, e.banner].filter(Boolean).map(n => n.getBoundingClientRect().bottom - rect.top);
    const top = Math.max(0, ...bottoms);
    const bottom = e.controls ? Math.max(0, rect.bottom - e.controls.getBoundingClientRect().top) + GAP_PX : 0;
    return { top, bottom };
  }

  function apply(e, l, dpr, snap) {
    const v = e.video, r = e.remote;
    if (snap) { r.dataset.snap = '1'; clearTimeout(snapTimer); snapTimer = setTimeout(() => { if (r.dataset) delete r.dataset.snap; }, 60); }
    if (l.full) { v.style.left = '0'; v.style.top = '0'; v.style.width = '100%'; v.style.height = '100%'; }
    else { v.style.left = l.x / dpr + 'px'; v.style.top = l.y / dpr + 'px'; v.style.width = l.w / dpr + 'px'; v.style.height = l.h / dpr + 'px'; }
    r.dataset.fit = l.full ? 'fill' : 'box';
  }

  function tick(fromResize) {
    if (!root || !root.isConnected) return;
    const e = els();
    if (!e.remote || !e.video || e.video.hidden || !e.video.videoWidth || !e.video.videoHeight) { if (last || e.remote?.dataset.fit) reset(e); return; }
    const rect = root.getBoundingClientRect();
    if (rect.width < 50 || rect.height < 50) return;
    const dpr = window.devicePixelRatio || 1, W = Math.round(rect.width * dpr), H = Math.round(rect.height * dpr), now = performance.now();

    sizes.push({ w: e.video.videoWidth, h: e.video.videoHeight, t: now });
    sizes = sizes.filter(s => now - s.t <= FIT.WINDOW_MS);
    const first = !size.used;
    size = settle(size, median(sizes), now);
    const u = size.used;
    mode = nextMode(mode, W, H, u.w, u.h, now);
    const ins = insets(e, rect);
    const l = layout(W, H, u.w, u.h, mode.mode, { top: ins.top * dpr, bottom: ins.bottom * dpr });
    const key = [W, H, l.full, l.x, l.y, l.w, l.h].join();
    if (key !== lastWH || !e.remote.dataset.fit) {
      const snap = first || fromResize === true || (last && (last.W !== W || last.H !== H));
      apply(e, l, dpr, snap);
      lastWH = key;
    }
    last = { W, H, l, u };
    if (e.chip) e.chip.hidden = !isLow(u, l.full);

    // blur or dark background: dropped frames of the picture itself + how long the last drawing took
    // (measured over at least 1 s: a resize event right after a tick would be a handful of frames; between two
    // measurements the last answer stands, so the clock in nextTier sees one steady reading)
    try {
      const q = e.video.getVideoPlaybackQuality && e.video.getVideoPlaybackQuality();
      if (q && (!prevQ || now - prevQ.at >= 1000)) {
        if (prevQ && q.totalVideoFrames > prevQ.t) lastDrop = (q.droppedVideoFrames - prevQ.d) / Math.max(1, q.totalVideoFrames - prevQ.t);
        prevQ = { t: q.totalVideoFrames, d: q.droppedVideoFrames, at: now };
      }
    } catch { }
    const drop = lastDrop;
    const wasDark = tier && tier.tier === 'dark';
    tier = nextTier(tier, { drop: Math.max(0, drop), cost: drawing() ? cost : 0, reduced: reduced() || !canvasOk(e) }, now);
    e.remote.dataset.bg = tier.tier;
    if (wasDark !== (tier.tier === 'dark')) drawn = false;
    schedule(e);
  }

  function canvasOk(e) {
    if (!e.canvas) return false;
    if (ctx && ctx.canvas === e.canvas) return true;
    try { ctx = e.canvas.getContext('2d', { alpha: false }); } catch { ctx = null; }
    return !!ctx;
  }
  const drawing = () => !!last && !last.l.full && tier && tier.tier === 'blur' && !document.hidden;

  function schedule(e) {
    const want = drawing() && canvasOk(e);
    if (want && !drawTimer) drawTimer = setInterval(draw, DRAW_MS);
    else if (!want && drawTimer) { clearInterval(drawTimer); drawTimer = 0; }
  }

  /// A 36-px-tall copy of the picture with the stage's own shape, covering every edge; CSS scales it up, so the blur
  /// costs about 1.5 thousand pixels, 5 times a second, and no filter ever touches a full-screen layer.
  function draw() {
    const e = els();
    if (!e.canvas || !e.video || !last || last.l.full || document.hidden || e.video.readyState < 2) return;
    if (!canvasOk(e)) return;
    const t0 = performance.now(), c = e.canvas, ch = CANVAS_H, cw = Math.max(16, Math.min(96, Math.round(ch * last.W / last.H)));
    if (c.width !== cw || c.height !== ch) { c.width = cw; c.height = ch; }
    const r = coverRect(cw, ch, e.video.videoWidth, e.video.videoHeight);
    try {
      if ('filter' in ctx) ctx.filter = 'blur(2px)';
      ctx.drawImage(e.video, r.x - 2, r.y - 2, r.w + 4, r.h + 4);   // 2 px over each edge: the blur has no transparent rim
      if ('filter' in ctx) ctx.filter = 'none';
      ctx.fillStyle = 'rgba(8,14,11,.52)'; ctx.fillRect(0, 0, cw, ch);   // one even dim (no vignette: the blur is flat up to every edge)
      drawn = true;
    } catch { /* a frame that is not ready: the next one will do */ }
    cost = cost * .7 + (performance.now() - t0) * .3;
  }

  function attach(stage) {
    detach();
    root = stage || null;
    if (!root) return;
    timer = setInterval(() => tick(false), TICK_MS);
    if (typeof ResizeObserver !== 'undefined') { ro = new ResizeObserver(() => tick(true)); ro.observe(root); }
    document.addEventListener('visibilitychange', onVis);
    tick(true);
  }
  function onVis() { if (!document.hidden) tick(false); }

  function detach(stage) {
    if (stage && stage !== root) return;
    const e = root ? els() : null;
    clearInterval(timer); clearInterval(drawTimer); clearTimeout(snapTimer); timer = 0; drawTimer = 0;
    if (ro) { ro.disconnect(); ro = null; }
    document.removeEventListener('visibilitychange', onVis);
    reset(e); tier = null; ctx = null; cost = 0; root = null;
  }

  window.ipopCallFit = { attach, detach, ...api };
})();
