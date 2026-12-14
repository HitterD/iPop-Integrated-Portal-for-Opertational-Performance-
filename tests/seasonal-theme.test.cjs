const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');

const seasonal = require(path.join(__dirname, '..', 'src', 'IPop.Web', 'wwwroot', 'js', 'seasonal.js'));

test('isDecemberWib activates strictly on 1-31 December WIB (UTC+7)', () => {
  const novEndWib = Date.UTC(2026, 10, 30, 16, 59, 59, 999); // 2026-11-30 23:59:59.999 WIB
  const decStartWib = Date.UTC(2026, 10, 30, 17, 0, 0, 0);   // 2026-12-01 00:00:00.000 WIB
  const decEndWib = Date.UTC(2026, 11, 31, 16, 59, 59, 999); // 2026-12-31 23:59:59.999 WIB
  const janStartWib = Date.UTC(2026, 11, 31, 17, 0, 0, 0);   // 2027-01-01 00:00:00.000 WIB

  assert.equal(seasonal.isDecemberWib(novEndWib), false);
  assert.equal(seasonal.isDecemberWib(decStartWib), true);
  assert.equal(seasonal.isDecemberWib(decEndWib), true);
  assert.equal(seasonal.isDecemberWib(janStartWib), false);
});

test('msUntilNextWibMonthChange returns exact ms until midnight WIB month boundary', () => {
  const beforeDec = Date.UTC(2026, 10, 30, 16, 59, 55, 0);
  assert.equal(seasonal.msUntilNextWibMonthChange(beforeDec), 5000);

  const beforeJan = Date.UTC(2026, 11, 31, 16, 59, 55, 0);
  assert.equal(seasonal.msUntilNextWibMonthChange(beforeJan), 5000);
});

test('shouldActivateXmas respects WIB December schedule and per-user opt-out', () => {
  const inDec = Date.UTC(2026, 11, 14, 12, 0, 0);
  const inJan = Date.UTC(2027, 0, 1, 12, 0, 0);

  assert.equal(seasonal.shouldActivateXmas({ nowMs: inDec, optedOut: false }), true);
  assert.equal(seasonal.shouldActivateXmas({ nowMs: inDec, optedOut: true }), false);
  assert.equal(seasonal.shouldActivateXmas({ nowMs: inJan, optedOut: false }), false);
  assert.equal(seasonal.shouldActivateXmas({ nowMs: inJan, optedOut: true }), false);
});

test('controller toggles theme-xmas across open-tab boundary transitions and visibility pause', () => {
  const classes = new Set();
  const listeners = new Map();
  let nowMs = Date.UTC(2026, 10, 30, 16, 59, 55, 0); // 5s before Dec 1 WIB
  let scheduled = null;
  const fakeDoc = {
    hidden: false,
    documentElement: {
      classList: {
        toggle: (cls, force) => (force ? classes.add(cls) : classes.delete(cls)),
        contains: cls => classes.has(cls),
      },
      dataset: { theme: 'light' },
    },
    querySelectorAll: () => [],
    querySelector: () => null,
    addEventListener: (ev, fn) => listeners.set(ev, fn),
  };
  const fakeWin = {
    addEventListener: () => {},
    matchMedia: () => ({ matches: false, addEventListener: () => {} }),
  };

  const ctrl = seasonal.createController({
    document: fakeDoc,
    window: fakeWin,
    now: () => nowMs,
    setTimeoutFn: (fn, ms) => { scheduled = { fn, ms }; return 1; },
    clearTimeoutFn: () => { scheduled = null; },
  });

  ctrl.start();
  assert.equal(classes.has('theme-xmas'), false);
  assert.ok(scheduled && scheduled.ms <= 5100);

  // Advance across Nov 30 23:59:59 -> Dec 1 00:00:00 WIB while tab stays open
  nowMs = Date.UTC(2026, 10, 30, 17, 0, 0, 0);
  scheduled.fn();
  assert.equal(classes.has('theme-xmas'), true);

  // Tab hidden pauses CSS glow animations via xm-paused
  fakeDoc.hidden = true;
  listeners.get('visibilitychange')();
  assert.equal(classes.has('xm-paused'), true);
  fakeDoc.hidden = false;
  listeners.get('visibilitychange')();
  assert.equal(classes.has('xm-paused'), false);

  // Opt-out immediately disables theme-xmas; opting back in restores it
  ctrl.setOptOut(true);
  assert.equal(classes.has('theme-xmas'), false);
  ctrl.setOptOut(false);
  assert.equal(classes.has('theme-xmas'), true);

  // Advance across Dec 31 23:59:59 -> Jan 1 00:00:00 WIB while tab stays open
  nowMs = Date.UTC(2026, 11, 31, 17, 0, 0, 0);
  ctrl.sync();
  assert.equal(classes.has('theme-xmas'), false);
});
