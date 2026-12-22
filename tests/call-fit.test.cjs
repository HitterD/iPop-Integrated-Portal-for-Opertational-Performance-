// How the other person's camera sits on the full 1:1 video screen (js/call-fit.js): owner decisions 2026-12-22 —
// a box of at most 2x on a blur, never cut for 4:3 / portrait, never under a bar, no jumping back and forth.
const test = require('node:test');
const assert = require('node:assert/strict');
const F = require('../src/IPop.Web/wwwroot/js/call-fit.js');

const SCREENS = { fhd: [1920, 1080], hd: [1366, 768] };
// room for the top bar and the button bar at 1080p / 768p (device pixels, scale unit 1 / 0.8)
const INS = { fhd: { top: 76, bottom: 150 }, hd: { top: 61, bottom: 125 } };
const box = (scr, w, h, mode = 'box') => F.layout(...SCREENS[scr], w, h, mode, INS[scr]);

test('the limit is 2x and the thresholds scale with it', () => {
  assert.equal(F.FIT.R_MAX, 2);
  assert.ok(F.FIT.EXIT === F.FIT.R_MAX && F.FIT.ENTER > F.FIT.EXIT && F.FIT.ENTER < F.FIT.EXIT * 1.25);
});

test('640x360 on 1080p is a 1280x720 box, centred between the bars', () => {
  const l = box('fhd', 640, 360);
  assert.deepEqual([l.full, l.w, l.h, l.k], [false, 1280, 720, 2]);
  assert.equal(l.x, 320);
  assert.ok(l.y >= INS.fhd.top && l.y + l.h <= 1080 - INS.fhd.bottom, 'between the bars');
});

test('320x180 is also capped at 2x (a 640x360 box, never more)', () => {
  const l = box('fhd', 320, 180);
  assert.deepEqual([l.w, l.h], [640, 360]);
});

test('4:3 is shown whole, never cut, never under a bar', () => {
  for (const scr of ['fhd', 'hd']) {
    const l = box(scr, 480, 360);
    assert.equal(l.full, false);
    assert.ok(Math.abs(l.w / l.h - 4 / 3) < 0.01, 'same shape as the picture: nothing is cut');
    assert.ok(l.y >= INS[scr].top && l.y + l.h <= SCREENS[scr][1] - INS[scr].bottom, scr);
  }
  assert.equal(F.isCover(1920, 1080, 480, 360), false);
});

test('portrait is shown whole between the bars on 1366x768 (it shrinks a little instead of going under the button bar)', () => {
  const l = box('hd', 360, 640);
  assert.equal(l.full, false);
  assert.ok(Math.abs(l.w / l.h - 360 / 640) < 0.01);
  assert.ok(l.y >= INS.hd.top && l.y + l.h <= 768 - INS.hd.bottom + 1, 'clear of both bars');
  assert.ok(l.k < 1, 'sharp, just smaller than natural');
  assert.ok(box('fhd', 360, 640).h <= 1080 - 76 - 150);
});

test('a 16:9 picture that is sharp enough fills the screen; a low one is a box', () => {
  assert.equal(F.layout(1920, 1080, 1280, 720, 'fill', INS.fhd).full, true);     // 1.5x
  assert.equal(F.layout(1920, 1080, 960, 540, 'fill', INS.fhd).full, true);      // 2x: still within the limit
  assert.equal(F.layout(1366, 768, 640, 360, 'fill', INS.hd).full, true);        // 2.13x: inside the dead band, stays filling
  assert.equal(F.nextMode(null, 1920, 1080, 640, 360, 0).mode, 'box');          // 3x
  assert.equal(F.nextMode(null, 1366, 768, 640, 360, 0).mode, 'box');            // 2.13x on a first look = over EXIT 2: box
  assert.equal(F.nextMode(null, 1366, 768, 960, 540, 0).mode, 'fill');
  assert.equal(F.nextMode(null, 1920, 1080, 1920, 1080, 0).mode, 'fill');
});

test('a cover that would cut more than 12% becomes a box (21:9 screen, 16:9 picture)', () => {
  assert.equal(F.isCover(2560, 1080, 1280, 720), false);
  assert.equal(F.nextMode({ mode: 'fill', since: null }, 2560, 1080, 1280, 720, 0).mode, 'box');
  assert.equal(F.isCover(1920, 1200, 1280, 720), true);    // 16:10 screen cuts 10%: still a fill
});

test('fill -> box needs 3 s above the upper threshold, box -> fill is at once at 2x or less', () => {
  let m = { mode: 'fill', since: null };
  m = F.nextMode(m, 1920, 1080, 640, 360, 1000);            // 3x
  assert.equal(m.mode, 'fill');
  m = F.nextMode(m, 1920, 1080, 640, 360, 3900);
  assert.equal(m.mode, 'fill');
  m = F.nextMode(m, 1920, 1080, 640, 360, 4000);
  assert.equal(m.mode, 'box');
  assert.equal(F.nextMode(m, 1920, 1080, 960, 540, 4100).mode, 'fill');   // exactly 2x
  // between 2 and 2.3 the current state stays (no flapping)
  assert.equal(F.nextMode({ mode: 'box', since: null }, 1366, 768, 640, 360, 9000).mode, 'box');
  assert.equal(F.nextMode({ mode: 'fill', since: null }, 1366, 768, 640, 360, 9000).mode, 'fill');
  // a dip back under the threshold resets the dwell
  let d = F.nextMode({ mode: 'fill', since: null }, 1920, 1080, 640, 360, 0);
  d = F.nextMode(d, 1920, 1080, 1280, 720, 2000);
  assert.deepEqual(d, { mode: 'fill', since: null });
});

test('the received size: the median of a window, a dead band, 4 s to grow and 1.5 s to shrink', () => {
  assert.deepEqual(F.median([{ w: 640, h: 360 }, { w: 1280, h: 720 }, { w: 640, h: 360 }]), { w: 640, h: 360 });
  assert.equal(F.median([]), null);
  let s = F.settle(null, { w: 640, h: 360 }, 0);
  assert.deepEqual(s.used, { w: 640, h: 360 });
  s = F.settle(s, { w: 660, h: 371 }, 100);                                  // +3%: ignored
  assert.deepEqual(s, { used: { w: 640, h: 360 }, pend: null });
  s = F.settle(s, { w: 1280, h: 720 }, 1000);
  s = F.settle(s, { w: 1280, h: 720 }, 4900);
  assert.deepEqual(s.used, { w: 640, h: 360 }, 'still 640 after 3.9 s');
  s = F.settle(s, { w: 1280, h: 720 }, 5000);
  assert.deepEqual(s.used, { w: 1280, h: 720 }, 'grew after 4 s');
  s = F.settle(s, { w: 640, h: 360 }, 6000);
  s = F.settle(s, { w: 640, h: 360 }, 7400);
  assert.deepEqual(s.used, { w: 1280, h: 720 });
  s = F.settle(s, { w: 640, h: 360 }, 7500);
  assert.deepEqual(s.used, { w: 640, h: 360 }, 'shrank after 1.5 s');
});

test('a link that dips for 1 s every 5 s never changes the size', () => {
  let s = F.settle(null, { w: 1280, h: 720 }, 0), changes = 0, used = s.used.w;
  for (let t = 500; t <= 60000; t += 500) {
    const cand = t % 5000 < 1000 ? { w: 640, h: 360 } : { w: 1280, h: 720 };
    s = F.settle(s, cand, t);
    if (s.used.w !== used) { changes++; used = s.used.w; }
  }
  assert.equal(changes, 0, 'a dip shorter than 1.5 s never shrinks it');
});

test('the chip is for low resolution only, not for a portrait or 4:3 shape', () => {
  assert.equal(F.isLow({ w: 640, h: 360 }, false), true);
  assert.equal(F.isLow({ w: 480, h: 360 }, false), true);       // genuinely low: 360 on the short side
  assert.equal(F.isLow({ w: 960, h: 540 }, false), false);
  assert.equal(F.isLow({ w: 360, h: 640 }, false), true);       // a 360-wide portrait picture IS low resolution ...
  assert.equal(F.isLow({ w: 720, h: 1280 }, false), false);     // ... a sharp portrait one is not just because of its shape
  assert.equal(F.isLow({ w: 1280, h: 960 }, false), false);     // sharp 4:3
  assert.equal(F.isLow({ w: 640, h: 360 }, true), false);       // filling the screen: no chip
  assert.equal(F.isLow(null, false), false);
});

test('the box never leaves the stage or the room between the bars, at any window size', () => {
  for (const [W, H] of [[1920, 1080], [1366, 768], [1280, 640], [900, 560], [820, 500], [2560, 1440], [3840, 2160]]) {
    for (const [w, h] of [[640, 360], [480, 360], [360, 640], [320, 180], [1280, 720], [1280, 960]]) {
      const ins = { top: 76 * H / 1080, bottom: 150 * H / 1080 };
      const l = F.layout(W, H, w, h, 'box', ins);
      assert.ok(l.x >= 0 && l.x + l.w <= W, `${W}x${H} ${w}x${h} inside width`);
      assert.ok(l.y >= ins.top - 1 && l.y + l.h <= H - ins.bottom + 1, `${W}x${H} ${w}x${h} between the bars`);
      assert.ok(l.k <= F.FIT.R_MAX + 1e-9);
      assert.ok(Math.abs(l.w / l.h - w / h) < 0.02, 'never cut or squeezed');
    }
  }
});

test('zoom 50% / 67% (device pixels double) keep the same rules', () => {
  // zoom out: the viewport has more CSS px, but device pixels are the same: the box is the same share of the screen
  const a = F.layout(1920, 1080, 640, 360, 'box', { top: 76, bottom: 150 });
  const b = F.layout(3840, 2160, 640, 360, 'box', { top: 152, bottom: 300 });
  assert.equal(b.k, 2); assert.equal(a.k, 2);
  assert.ok(b.w / 3840 < a.w / 1920, 'on a 4K stage the same picture is a smaller share of it, still 2x');
});

test('the blurred copy covers every edge (no strip)', () => {
  for (const [cw, ch, w, h] of [[64, 36, 640, 360], [64, 36, 360, 640], [20, 36, 1280, 720], [96, 36, 480, 360]]) {
    const r = F.coverRect(cw, ch, w, h);
    assert.ok(r.x <= 1e-9 && r.y <= 1e-9 && r.x + r.w >= cw - 1e-9 && r.y + r.h >= ch - 1e-9, `${cw}x${ch} <- ${w}x${h}`);
  }
});

test('blur falls back to dark on a struggling device and comes back after 30 s of calm, at most twice', () => {
  const ok = { drop: 0, cost: 1, reduced: false }, bad = { drop: 0.3, cost: 1, reduced: false };
  let st = null, t = 0;
  for (let i = 0; i < 4; i++) st = F.nextTier(st, bad, (t += 1000));
  assert.equal(st.tier, 'blur', '4 bad seconds are not enough');
  st = F.nextTier(st, ok, (t += 1000));
  for (let i = 0; i < 4; i++) st = F.nextTier(st, bad, (t += 1000));
  assert.equal(st.tier, 'blur', 'a good second in between resets the count');
  st = F.nextTier(st, ok, (t += 1000));
  for (let i = 0; i < 6; i++) st = F.nextTier(st, bad, (t += 1000));
  assert.equal(st.tier, 'dark');
  for (let i = 0; i < 29; i++) st = F.nextTier(st, ok, (t += 1000));
  assert.equal(st.tier, 'dark', '29 calm seconds are not enough');
  st = F.nextTier(st, ok, (t += 1000)); st = F.nextTier(st, ok, (t += 1000));
  assert.equal(st.tier, 'blur', 'back after 30 s');
  // slow drawing alone is also a reason
  let slow = F.nextTier(null, { drop: 0, cost: 20, reduced: false }, 0);
  for (let i = 0; i < 5; i++) slow = F.nextTier(slow, { drop: 0, cost: 20, reduced: false }, 1000 * (i + 1));
  assert.equal(slow.tier, 'dark');
  // a second fall, then it stays dark for the rest of the call
  for (let i = 0; i < 6; i++) st = F.nextTier(st, bad, (t += 1000));
  assert.equal(st.tier, 'dark'); assert.equal(st.falls, 2);
  for (let i = 0; i < 90; i++) st = F.nextTier(st, ok, (t += 1000));
  assert.equal(st.tier, 'dark');
});

test('prefers-reduced-transparency means dark straight away, and the blur may come back when it is off', () => {
  let st = F.nextTier(null, { drop: 0, cost: 0, reduced: true }, 0);
  assert.equal(st.tier, 'dark');
  st = F.nextTier(st, { drop: 0, cost: 0, reduced: false }, 1000);
  for (let t = 2000; t <= 40000; t += 1000) st = F.nextTier(st, { drop: 0, cost: 0, reduced: false }, t);
  assert.equal(st.tier, 'blur');
});

test('the dark fallback counts clock time, not calls: 500 ms ticks plus resize events still take 5 s', () => {
  const bad = { drop: 0.3, cost: 1, reduced: false };
  let st = null, calls = 0, t = 0;
  // a call every 500 ms and an extra one 100 ms after each (a ResizeObserver event): 4 calls per second
  for (; t < 4900; t += 100) { if (t % 500 === 0 || t % 500 === 100) { st = F.nextTier(st, bad, t); calls++; } }
  assert.equal(st.tier, 'blur', `still blur after ${calls} calls in 4.9 s`);
  st = F.nextTier(st, bad, 4999);
  assert.equal(st.tier, 'blur');
  st = F.nextTier(st, bad, 5000);
  assert.equal(st.tier, 'dark', 'dark at 5 s');
  // and a 500 ms cadence needs 11 calls, not 5
  let s2 = null, n = 0;
  for (let t2 = 0; s2 === null || s2.tier === 'blur'; t2 += 500) { s2 = F.nextTier(s2, bad, t2); n++; }
  assert.equal(n, 11);
  // a good reading in the middle restarts the 5 s
  let s3 = null;
  for (let t3 = 0; t3 < 4000; t3 += 500) s3 = F.nextTier(s3, bad, t3);
  s3 = F.nextTier(s3, { drop: 0, cost: 1, reduced: false }, 4000);
  for (let t3 = 4500; t3 < 9000; t3 += 500) s3 = F.nextTier(s3, bad, t3);
  assert.equal(s3.tier, 'blur');
  s3 = F.nextTier(s3, bad, 9500);
  assert.equal(s3.tier, 'dark');
});
