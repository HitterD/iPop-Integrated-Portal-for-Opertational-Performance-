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
  assert.equal(F.nextMode(null, 1920, 1080, 640, 360), 'box');          // 3x
  assert.equal(F.nextMode(null, 1366, 768, 640, 360), 'box');            // 2.13x on a first look = over EXIT 2: box
  assert.equal(F.nextMode(null, 1366, 768, 960, 540), 'fill');
  assert.equal(F.nextMode(null, 1920, 1080, 1920, 1080), 'fill');
});

test('a cover that would cut more than 16% becomes a box (21:9 screen, 16:9 picture)', () => {
  assert.equal(F.isCover(2560, 1080, 1280, 720), false);
  assert.equal(F.nextMode('fill', 2560, 1080, 1280, 720), 'box');
  assert.equal(F.isCover(1920, 1200, 1280, 720), true);    // 16:10 screen cuts 10%: still a fill
});

test('fill -> box as soon as filling needs more than 2.3x, box -> fill only at 2x or less', () => {
  assert.equal(F.nextMode('fill', 1920, 1080, 640, 360), 'box');        // 3x: at once
  assert.equal(F.nextMode('box', 1920, 1080, 960, 540), 'fill');        // exactly 2x
  // between 2 and 2.3 the current state stays (no flapping)
  assert.equal(F.nextMode('box', 1366, 768, 640, 360), 'box');
  assert.equal(F.nextMode('fill', 1366, 768, 640, 360), 'fill');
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

// ---------- smoke BIGIS 346 on main 6eb033e1: four findings ----------

// 900x600: scale unit 0.8: top bar 61, button row 88, my view 173x108 (+10 px of air round it)
const SMALL = { W: 900, H: 600, ins: { top: 61, bottom: 88 } };
const TILES = {
  br: { x: 703, y: 393, w: 193, h: 128 }, bl: { x: 4, y: 393, w: 193, h: 128 },
  tr: { x: 703, y: 51, w: 193, h: 128 }, tl: { x: 4, y: 51, w: 193, h: 128 },
};
const hits = (a, b) => a.x < b.x + b.w && a.x + a.w > b.x && a.y < b.y + b.h && a.y + a.h > b.y;

test('900x600: my own view never covers the box, in any of the four corners', () => {
  for (const [w, h] of [[480, 360], [320, 180], [360, 640], [720, 1280], [960, 720], [480, 270]]) {
    const free = F.layout(SMALL.W, SMALL.H, w, h, 'box', SMALL.ins);
    for (const [corner, tile] of Object.entries(TILES)) {
      const l = F.layout(SMALL.W, SMALL.H, w, h, 'box', SMALL.ins, tile);
      const at = `${w}x${h} ${corner} ${JSON.stringify(l)}`;
      assert.ok(!hits(l, tile), 'covered: ' + at);
      assert.ok(l.x >= 0 && l.x + l.w <= SMALL.W && l.y >= SMALL.ins.top - 1 && l.y + l.h <= SMALL.H - SMALL.ins.bottom + 1, 'outside: ' + at);
      assert.ok(Math.abs(l.w / l.h - w / h) < 0.02 && l.k <= F.FIT.R_MAX + 1e-9, 'shape / limit: ' + at);
      assert.ok(l.w >= free.w * 0.85, 'made room without shrinking it much: ' + at);
    }
  }
});

test('a box that is clear of my view stays exactly centred (large screens do not change)', () => {
  const tile = { x: 1920 - 18 - 216 - 10, y: 1080 - 150 - 135 - 10, w: 236, h: 155 };
  assert.deepEqual(F.layout(1920, 1080, 640, 360, 'box', INS.fhd, tile), F.layout(1920, 1080, 640, 360, 'box', INS.fhd));
});

test('900x600: a sharp 16:9 picture fills the screen, 4:3 and portrait are whole', () => {
  assert.equal(F.nextMode(null, 900, 600, 1280, 720), 'fill');
  assert.equal(F.nextMode('box', 900, 600, 1280, 720), 'fill');
  for (const [w, h] of [[480, 360], [960, 720], [1280, 960], [360, 640], [720, 1280]]) {
    assert.equal(F.nextMode('fill', 900, 600, w, h), 'box', `${w}x${h}`);
    const l = F.layout(900, 600, w, h, 'fill', SMALL.ins);
    assert.ok(!l.full && Math.abs(l.w / l.h - w / h) < 0.02, `${w}x${h} is never cut`);
  }
  // a window with the picture's own shape cuts nothing: filling is fine there
  assert.equal(F.nextMode(null, 1200, 900, 1280, 960), 'fill');
});

// Drive the whole decision like the script does: a look every 500 ms at the picture arriving now.
function run(stage, sizeAt, until, ins) {
  let state = null, changes = 0, prev = null, worst = 0;
  const log = [];
  let last = null;
  for (let now = 0; now <= until; now += 500) {
    const [w, h] = sizeAt(now);
    const r = F.step(state, { W: stage[0], H: stage[1], w, h, ins, now });
    state = r.state;
    const l = r.layout, shown = `${l.full ? 'fill' : 'box'} ${l.w}x${l.h}`;
    worst = Math.max(worst, l.w / w, l.h / h);
    if (prev && shown !== prev) { changes++; log.push([now, shown]); }
    prev = shown;
    last = r;
  }
  return { changes, worst, log, last };
}
const HD = [1280, 720], SD = [640, 360], TINY = [480, 270], FHD = [1920, 1080];

test('a drop in quality never stretches the picture more than 2.3x, not even for a moment', () => {
  const drop = to => run(FHD, t => (t < 10000 ? HD : to), 20000, INS.fhd);
  const a = drop(SD);                                   // filling 1920 -> 3x before the fix
  assert.ok(a.worst <= 2.3 + 1e-9, `worst ${a.worst}`);
  assert.deepEqual(a.log, [[10000, 'box 1280x720']], 'one change, at once');
  assert.equal(a.last.low, true);
  const b = run(FHD, t => (t < 10000 ? SD : TINY), 20000, INS.fhd);   // box -> box was 2.67x
  assert.ok(b.worst <= 2.3 + 1e-9, `worst ${b.worst}`);
  assert.deepEqual(b.log, [[10000, 'box 960x540']]);
});

test('a forced shrink does not ease: a transition would still show more than 2.3x on the way down', () => {
  let r = F.step(null, { W: 1920, H: 1080, w: 1280, h: 720, ins: INS.fhd, now: 0 });
  r = F.step(r.state, { W: 1920, H: 1080, w: 640, h: 360, ins: INS.fhd, now: 40 });
  assert.equal(r.snap, true);
  r = F.step(r.state, { W: 1920, H: 1080, w: 640, h: 360, ins: INS.fhd, now: 540 });
  assert.equal(r.snap, false);
});

test('a new shape (4:3 or portrait after 16:9) is followed at once, so it is never cut meanwhile', () => {
  for (const [W, H] of [[900, 600], [1920, 1080]]) {
    let r = F.step(null, { W, H, w: 1280, h: 720, ins: SMALL.ins, now: 0 });
    assert.equal(r.layout.full, true);
    for (const [w, h] of [[480, 360], [360, 640], [1280, 960]]) {
      r = F.step(r.state, { W, H, w, h, ins: SMALL.ins, now: 100 });
      assert.ok(!r.layout.full && Math.abs(r.layout.w / r.layout.h - w / h) < 0.02, `${w}x${h} on ${W}x${H}`);
    }
  }
});

test('a flickering link does not make the picture jump back and forth', () => {
  for (const [lowFor, period] of [[500, 2000], [1000, 2000], [1000, 5000], [1000, 10000], [1000, 15000], [2500, 5000]]) {
    const r = run(FHD, t => (t >= 10000 && (t - 10000) % period < lowFor ? SD : HD), 190000, INS.fhd);
    assert.ok(r.worst <= 2.3 + 1e-9, `worst ${r.worst}`);
    assert.ok(r.changes <= 5, `low ${lowFor} of ${period} ms: ${r.changes} changes in 3 minutes`);
    const late = r.log.filter(([at]) => at > 100000);
    assert.equal(late.length, 0, `low ${lowFor} of ${period} ms still moving: ${JSON.stringify(late)}`);
  }
});

test('after a drop the picture grows back once the better size has held 4 s', () => {
  const r = run(FHD, t => (t < 10000 || t >= 20000 ? HD : SD), 40000, INS.fhd);
  assert.deepEqual(r.log.map(x => x[1]), ['box 1280x720', 'fill 1920x1080']);
  assert.ok(r.log[1][0] >= 24000 && r.log[1][0] <= 27000, `back at ${r.log[1][0]}`);
  assert.equal(r.last.low, false);
});

test('the chip does not stay on a sharp picture while the box still waits to grow (second drop: 8 s)', () => {
  // drop, back, drop again soon after growing back: the box now waits 8 s, the chip only 4 s
  const at = until => run(FHD, t => ((t >= 10000 && t < 20000) || (t >= 30000 && t < 35000) ? SD : HD), until, INS.fhd).last;
  assert.equal(at(38000).low, true, 'sharp for 3 s only');
  const r = at(40000);
  assert.equal(r.layout.full, false, 'still the small box');
  assert.equal(r.low, false);
  assert.equal(at(45000).layout.full, true);
});

test('the chip does not blink on a link that flickers', () => {
  for (const [lowFor, period] of [[1000, 2000], [1500, 3000], [2500, 5000]]) {
    let state = null, toggles = 0, prev = null;
    for (let now = 0; now <= 100000; now += 500) {
      const [w, h] = now >= 10000 && (now - 10000) % period < lowFor ? SD : HD;
      const r = F.step(state, { W: 1920, H: 1080, w, h, ins: INS.fhd, now }); state = r.state;
      if (prev !== null && r.low !== prev) toggles++;
      prev = r.low;
    }
    assert.equal(toggles, 1, `low ${lowFor} of ${period} ms`);
  }
});

// ---------- the chip leaves on every way out (the DOM half, on a tiny fake page) ----------
function fakePage() {
  const vm = require('node:vm'), fs = require('node:fs'), path = require('node:path');
  const timers = new Map(); let id = 0, clock = 0;
  const node = extra => ({ dataset: {}, hidden: false, style: { removeProperty(p) { delete this[p]; } }, getBoundingClientRect: () => ({ left: 0, top: 0, right: 1920, bottom: 0, width: 0, height: 0 }), ...extra });
  const chip = node({ hidden: true });
  const win = { querySelector: s => (s === '[data-fit-chip]' ? chip : null) };
  const stage = () => {
    const video = node({ videoWidth: 640, videoHeight: 360, readyState: 0 });
    const remote = node({ querySelector: s => (s.startsWith('video') ? video : null) });
    const root = node({
      isConnected: true, video,
      getBoundingClientRect: () => ({ left: 0, top: 0, right: 1920, bottom: 1080, width: 1920, height: 1080 }),
      closest: () => (root.isConnected ? win : null),       // a removed element has no ancestors
      querySelector: s => (s === '.vx-remote' ? remote : null),
      addEventListener() { }, removeEventListener() { },
    });
    return root;
  };
  const window = { devicePixelRatio: 1 };
  vm.runInNewContext(fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot/js/call-fit.js'), 'utf8'), {
    window, document: { hidden: false, addEventListener() { }, removeEventListener() { } },
    performance: { now: () => clock },
    setInterval: fn => (timers.set(++id, fn), id), clearInterval: i => timers.delete(i),
    setTimeout: () => 0, clearTimeout() { },
  });
  const tick = () => { clock += 500; [...timers.values()].forEach(f => f()); };
  return { fit: window.ipopCallFit, chip, stage, tick, timers };
}

test('chip: they start sharing (the stage is gone and detach receives null)', () => {
  const p = fakePage(), a = p.stage();
  p.fit.attach(a);
  assert.equal(p.chip.hidden, false, 'low picture: chip up');
  a.isConnected = false;
  p.fit.detach(null);
  assert.equal(p.chip.hidden, true);
  assert.equal(p.timers.size, 0, 'nothing keeps running');
});

test('chip: their camera goes off', () => {
  const p = fakePage(), a = p.stage();
  p.fit.attach(a);
  a.video.hidden = true;
  p.tick();
  assert.equal(p.chip.hidden, true);
});

test('chip: a new stage without a picture never keeps an old chip', () => {
  const p = fakePage(), b = p.stage();
  b.video.hidden = true;
  p.chip.hidden = false;
  p.fit.attach(b);
  assert.equal(p.chip.hidden, true);
});

test('chip: the stage disappears and nobody calls detach', () => {
  const p = fakePage(), a = p.stage();
  p.fit.attach(a);
  a.isConnected = false;
  p.tick();
  assert.equal(p.chip.hidden, true);
  assert.equal(p.timers.size, 0);
});

test('a late detach(null) of the old stage does not switch off the new one', () => {
  const p = fakePage(), a = p.stage(), b = p.stage();
  p.fit.attach(a);
  a.isConnected = false;
  p.fit.attach(b);
  p.fit.detach(null);
  assert.equal(p.chip.hidden, false, 'the new stage still shows its chip');
  assert.ok(p.timers.size > 0);
});
