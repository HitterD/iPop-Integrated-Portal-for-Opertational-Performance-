// How the other person's camera sits on the full-screen 1:1 video call (CallVideoStage Full, owner decision 2026-12-22,
// mockup reports/call-video-blur-mockup; the owner's final answers win over the mockup where they differ):
//  - a received picture that would be stretched more than 2x (device pixels) is NOT pulled over the whole screen: it
//    becomes a box in the middle, sharp, on a blurred copy of the same picture (cheap: a tiny canvas, see below);
//  - 4:3 and portrait pictures are never cut: they are a whole box (unless the window has their very shape); a 16:9
//    picture that is sharp enough keeps filling the screen (cover, at most 16% cut off: a 3:2 window such as 900x600);
//  - the box always sits BETWEEN the top bar and the button bar and moves aside for my own view (none of them ever
//    covers it); a filling picture still runs edge to edge under the glass bars, as the full-screen design always did;
//  - HARD LIMIT: the picture arriving now is never stretched more than 2.3x; a sudden drop is followed at once, without
//    easing; a new SHAPE (camera turned or changed, the link never does that) too, so it is never cut meanwhile;
//  - otherwise sizes follow the received resolution with a dead band + dwell (grow after 4 s, shrink after 1.5 s,
//    fill <-> box with two thresholds; after a sudden drop, growing back needs an unbroken better picture, longer each
//    time the link drops again), so a flickering link never makes the picture jump back and forth; changes eased 0.45 s;
//  - "Low video quality" chip only while the box is shown because the resolution really is low (short side < 540),
//    never just because the picture is portrait or 4:3; it also leaves once a sharp picture has arrived for 4 s;
//  - the blurred background falls back to a plain dark one on a struggling device (dropped frames, slow drawing,
//    prefers-reduced-transparency, no canvas); it comes back after 30 s of calm, at most twice per call.
// Everything is a pure function below (tests/call-fit.test.cjs); the DOM part only measures, calls them and writes
// style / data-* on elements Blazor never renders attributes for (so a re-render cannot undo it). Without this script
// the stage looks as before (video cover, edge to edge). Screen share never goes through here.
(function () {
  const FIT = {
    R_MAX: 2,          // a video pixel is never stretched over more than 2 device pixels while it is a box
    ENTER: 2.3,        // the hard limit on any stretch; fill -> box when filling needs more
    EXIT: 2,           // box -> fill when the factor needed to fill is this or lower
    GROW_MS: 4000,     // a bigger received picture must hold this long before the box grows
    GROW_MAX_MS: 32000, REGRET_MS: 30000,   // dropped again soon after growing back: wait twice as long next time
    SHRINK_MS: 1500,   // a smaller one is followed quickly (a soft picture would last too long otherwise)
    DEAD: 0.08,        // changes under 8% of the received size are ignored
    CROP_MAX: 0.16,    // a wide picture fills (is cut) only when at most 16% of it would be lost (16:9 on 3:2 = 15.6%)
    CROP_WHOLE: 0.01,  // 4:3 and portrait fill only where nothing is lost
    WIDE: 1.6,         // width / height from which a picture counts as wide (16:10, 16:9)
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
  function isCover(W, H, w, h) { return crop(W, H, w, h) <= (w / h >= FIT.WIDE ? FIT.CROP_MAX : FIT.CROP_WHOLE); }

  /// k: how many screen pixels one video pixel is stretched over to FILL the stage (cover when the shape allows it,
  /// else to fit it whole).
  function kFill(W, H, w, h) { return isCover(W, H, w, h) ? Math.max(W / w, H / h) : Math.min(W / w, H / h); }

  /// Fill <-> box with two thresholds; prev = 'fill' | 'box' | null (first look). A picture that may not be cut is
  /// always a box.
  function nextMode(prev, W, H, w, h) {
    if (!isCover(W, H, w, h)) return 'box';
    return kFill(W, H, w, h) <= (prev === 'fill' ? FIT.ENTER : FIT.EXIT) ? 'fill' : 'box';
  }

  /// The received size the box follows: a change outside the dead band must hold (4 s bigger, 1.5 s smaller).
  /// st = { used: {w,h}|null, pend: {dir, since}|null }; cand = the median of the last 3 s.
  function settle(st, cand, now, growMs = FIT.GROW_MS) {
    if (!cand) return st || { used: null, pend: null };
    if (!st || !st.used) return { used: cand, pend: null };
    const u = st.used;
    if (same(cand, u)) return { used: u, pend: null };
    const dir = cand.w * cand.h > u.w * u.h ? 'up' : 'down';
    const pend = st.pend && st.pend.dir === dir ? st.pend : { dir, since: now };
    return now - pend.since >= (dir === 'up' ? growMs : FIT.SHRINK_MS) ? { used: cand, pend: null } : { used: u, pend };
  }
  const same = (a, b) => Math.abs(a.w / b.w - 1) <= FIT.DEAD && Math.abs(a.h / b.h - 1) <= FIT.DEAD;
  const bigger = (a, b) => a.w * a.h > b.w * b.h && !same(a, b);

  /// Where the picture goes. ins = { top, bottom }: the room kept clear for the top bar and the button bar.
  /// 'fill' (only when the shape allows) = the whole stage; otherwise a box of at most R_MAX x its own size, whole
  /// (never cut), centred between the bars. The box never goes under a bar, nor under `tile` (my own view in a corner,
  /// { x, y, w, h } with its air): it then moves beside or above / below it, whichever keeps the picture bigger, and
  /// stays as close to the centre as that allows.
  function layout(W, H, w, h, mode, ins, tile) {
    if (mode === 'fill' && isCover(W, H, w, h)) return { full: true, x: 0, y: 0, w: W, h: H, k: kFill(W, H, w, h) };
    const t = Math.max(0, (ins && ins.top) || 0), b = Math.max(0, (ins && ins.bottom) || 0);
    const area = { l: 0, r: W, t, b: t + Math.max(1, H - t - b) };
    const place = a => {
      const k = Math.min(FIT.R_MAX, Math.max(1, a.r - a.l) / w, Math.max(1, a.b - a.t) / h);
      const bw = Math.max(1, Math.round(w * k)), bh = Math.max(1, Math.round(h * k));
      const near = (v, lo, hi) => Math.round(Math.min(Math.max(v, lo), Math.max(lo, hi)));
      return { full: false, x: near((W - bw) / 2, Math.ceil(a.l), Math.floor(a.r - bw)), y: near((area.t + area.b - bh) / 2, a.t, a.b - bh), w: bw, h: bh, k };
    };
    const box = place(area);
    if (!tile || box.x + box.w <= tile.x || box.x >= tile.x + tile.w || box.y + box.h <= tile.y || box.y >= tile.y + tile.h) return box;
    const beside = place(tile.x + tile.w / 2 > W / 2 ? { ...area, r: tile.x } : { ...area, l: tile.x + tile.w });
    const stacked = place(tile.y + tile.h / 2 > H / 2 ? { ...area, b: Math.min(area.b, tile.y) } : { ...area, t: Math.max(area.t, tile.y + tile.h) });
    return stacked.k > beside.k ? stacked : beside;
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

  /// One look at the picture (every 500 ms, and at once when the stage or the picture changes size).
  /// st = the state of the previous look or null; see = { W, H, w, h (arriving now), ins, tile, now }.
  /// Returns { state, layout, low (show the chip), snap (move there without easing) }.
  function step(st, see) {
    const { W, H, w, h, ins, tile, now } = see, cur = { w, h }, sample = { w, h, t: now };
    const s = st || { samples: [], used: null, pend: null, mode: null, held: false, grow: FIT.GROW_MS, regrewAt: null, sharp: null };
    const turned = !!s.used && Math.abs((w / h) / (s.used.w / s.used.h) - 1) > FIT.DEAD;
    let samples = turned ? [sample] : [...s.samples, sample].filter(x => now - x.t <= FIT.WINDOW_MS);
    let cand = median(samples);
    // held = small after a sudden drop: only an unbroken better picture counts towards growing back
    if (s.held && bigger(cand, s.used) && w * h < cand.w * cand.h) cand = cur;
    let { used, pend } = turned ? { used: cur, pend: null } : settle(s, cand, now, s.held ? s.grow : FIT.GROW_MS);
    let { held, grow, regrewAt } = s, snap = turned;
    if (turned) held = false;
    else if (held && bigger(used, s.used)) { held = false; regrewAt = now; }
    let mode = nextMode(s.mode, W, H, used.w, used.h);
    let l = layout(W, H, used.w, used.h, mode, ins, tile);
    if (Math.max(l.w / w, l.h / h) > FIT.ENTER) {   // the hard limit: no dwell, follow the picture arriving now
      grow = regrewAt != null && now - regrewAt < FIT.REGRET_MS ? Math.min(grow * 2, FIT.GROW_MAX_MS) : FIT.GROW_MS;
      held = true; used = cur; pend = null; samples = [sample]; snap = true;
      mode = nextMode(mode, W, H, w, h);
      l = layout(W, H, w, h, mode, ins, tile);
    }
    // the box may still be waiting to grow, but the chip must not call a sharp picture low. Since when it has been sharp:
    const sharp = isLow(cur, false) ? null : s.sharp ?? now;
    const low = isLow(used, l.full) && !(sharp != null && now - sharp >= FIT.GROW_MS);
    return { state: { samples, used, pend, mode, held, grow, regrewAt, sharp }, layout: l, low, snap };
  }

  const api = { FIT, median, crop, isCover, kFill, nextMode, settle, layout, step, isLow, coverRect, nextTier };
  if (typeof module !== 'undefined' && typeof window === 'undefined') { module.exports = api; return; }

  // ---------- DOM ----------
  const TICK_MS = 500, DRAW_MS = 200, CANVAS_H = 36, GAP_PX = 10;
  let root = null, timer = 0, drawTimer = 0, ro = null;
  // chip is kept: it lives in the top bar and outlives the stage, which can no longer find it once it is removed
  let chip = null, tile = null, state = null, tier = null;
  let last = null, prevQ = null, lastDrop = 0, cost = 0, lastWH = '', ctx = null, drawn = false, snapTimer = 0;

  const reduced = () => { try { return !!window.matchMedia && window.matchMedia('(prefers-reduced-transparency: reduce)').matches; } catch { return false; } };
  const els = () => {
    const remote = root && root.querySelector('.vx-remote');
    const video = remote && remote.querySelector('video[data-call-video="remote-camera"]');
    const win = root && root.closest('.callx-window');
    return { remote, video, self: root && root.querySelector('.vx-self'), chip: win && win.querySelector('[data-fit-chip]'), canvas: remote && remote.querySelector('canvas.vx-fitbg'), top: win && win.querySelector('.vx-top'), banner: win && win.querySelector('.vx-banner'), controls: win && win.querySelector('.callx-controls') };
  };

  function reset(e) {
    state = null; last = null; prevQ = null; lastDrop = 0; lastWH = ''; drawn = false;
    if (e && e.remote) { delete e.remote.dataset.fit; delete e.remote.dataset.bg; delete e.remote.dataset.snap; }
    if (e && e.video) ['left', 'top', 'width', 'height'].forEach(p => e.video.style.removeProperty(p));
    if (chip) chip.hidden = true;
  }

  function insets(e, rect) {
    // the top bar and, while I share my screen, the "You are sharing" banner under it
    const bottoms = [e.top, e.banner].filter(Boolean).map(n => n.getBoundingClientRect().bottom - rect.top);
    const top = Math.max(0, ...bottoms);
    const bottom = e.controls ? Math.max(0, rect.bottom - e.controls.getBoundingClientRect().top) + GAP_PX : 0;
    return { top, bottom };
  }

  /// My own view with GAP_PX of air, in device pixels of the stage. Kept where it was while it is being dragged.
  function selfTile(e, rect, dpr) {
    if (e.self && e.self.classList.contains('is-drag')) return tile;
    const r = e.self && e.self.getBoundingClientRect();
    return r && r.width ? { x: (r.left - rect.left - GAP_PX) * dpr, y: (r.top - rect.top - GAP_PX) * dpr, w: (r.width + 2 * GAP_PX) * dpr, h: (r.height + 2 * GAP_PX) * dpr } : null;
  }

  function apply(e, l, dpr, snap) {
    const v = e.video, r = e.remote;
    if (snap) { r.dataset.snap = '1'; clearTimeout(snapTimer); snapTimer = setTimeout(() => { if (r.dataset) delete r.dataset.snap; }, 60); }
    if (l.full) { v.style.left = '0'; v.style.top = '0'; v.style.width = '100%'; v.style.height = '100%'; }
    else { v.style.left = l.x / dpr + 'px'; v.style.top = l.y / dpr + 'px'; v.style.width = l.w / dpr + 'px'; v.style.height = l.h / dpr + 'px'; }
    r.dataset.fit = l.full ? 'fill' : 'box';
  }

  function tick(fromResize) {
    if (!root) return;
    if (!root.isConnected) { stop(); return; }   // removed and nobody told us
    const e = els();
    chip = e.chip || chip;
    if (!e.remote || !e.video || e.video.hidden || !e.video.videoWidth || !e.video.videoHeight) { if (last || e.remote?.dataset.fit) reset(e); return; }
    const rect = root.getBoundingClientRect();
    if (rect.width < 50 || rect.height < 50) return;
    const dpr = window.devicePixelRatio || 1, W = Math.round(rect.width * dpr), H = Math.round(rect.height * dpr), now = performance.now();

    const first = !state;
    const ins = insets(e, rect);
    tile = selfTile(e, rect, dpr);
    const r = step(state, { W, H, w: e.video.videoWidth, h: e.video.videoHeight, ins: { top: ins.top * dpr, bottom: ins.bottom * dpr }, tile, now });
    const l = r.layout;
    state = r.state;
    const key = [W, H, l.full, l.x, l.y, l.w, l.h].join();
    if (key !== lastWH || !e.remote.dataset.fit) {
      const snap = first || r.snap || fromResize === true || (last && (last.W !== W || last.H !== H));
      apply(e, l, dpr, snap);
      lastWH = key;
    }
    last = { W, H, l };
    if (chip) chip.hidden = !r.low;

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
    stop();
    root = stage || null;
    if (!root) return;
    chip = els().chip;
    if (chip) chip.hidden = true;
    timer = setInterval(() => tick(false), TICK_MS);
    if (typeof ResizeObserver !== 'undefined') { ro = new ResizeObserver(() => tick(true)); ro.observe(root); }
    root.addEventListener('resize', onVideoSize, true);   // the picture changed size: a drop is followed at once
    document.addEventListener('visibilitychange', onVis);
    tick(true);
  }
  function onVis() { if (!document.hidden) tick(false); }
  function onVideoSize() { tick(false); }

  function stop() {
    const e = root ? els() : null;
    clearInterval(timer); clearInterval(drawTimer); clearTimeout(snapTimer); timer = 0; drawTimer = 0;
    if (ro) { ro.disconnect(); ro = null; }
    if (root) root.removeEventListener('resize', onVideoSize, true);
    document.removeEventListener('visibilitychange', onVis);
    reset(e); chip = null; tile = null; tier = null; ctx = null; cost = 0; root = null;
  }

  /// stage = null when Blazor has already removed it (CallVideoStage disposes after an await): then it is ours to stop,
  /// unless a newer stage that is on screen has attached meanwhile.
  function detach(stage) {
    if (stage ? stage !== root : root && root.isConnected) return;
    stop();
  }

  window.ipopCallFit = { attach, detach, ...api };
})();
