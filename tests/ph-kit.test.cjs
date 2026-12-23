// node --test tests/ph-kit.test.cjs — pure parts of the phone kit (wwwroot/js/ph-kit.js).
const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');
const K = require(path.join(__dirname, '..', 'src', 'IPop.Web', 'wwwroot', 'js', 'ph-kit.js'));

test('sheet drag dismisses past 30 % of its height or on a fast flick', () => {
  assert.equal(K.dismissDecision(100, 600, 0.1), false);
  assert.equal(K.dismissDecision(181, 600, 0.1), true);
  assert.equal(K.dismissDecision(40, 600, 0.7), true);
  assert.equal(K.dismissDecision(-50, 600, 2), false, 'dragging up never dismisses');
  assert.equal(K.dismissDecision(0, 0, 0), false);
});

test('large title collapses once it has scrolled under the nav bar', () => {
  assert.equal(K.collapseState({ titleBottom: 120, navBottom: 94 }), false);
  assert.equal(K.collapseState({ titleBottom: 94, navBottom: 94 }), true);
  assert.equal(K.collapseState({ titleBottom: 10, navBottom: 94 }), true);
});

test('reorder target follows the pointer over row centres', () => {
  const centres = [26, 78, 130, 182];
  assert.equal(K.reorderTarget(centres, 0, 20), 0);
  assert.equal(K.reorderTarget(centres, 0, 100), 1);
  assert.equal(K.reorderTarget(centres, 3, 10), 0);
  assert.equal(K.reorderTarget(centres, 1, 500), 3);
  assert.equal(K.reorderTarget(centres, 2, 131), 2);
});

test('platform from the user agent', () => {
  assert.equal(K.platform('Mozilla/5.0 (Linux; Android 14; Pixel 7) Chrome/141 Mobile Safari/537.36'), 'android');
  assert.equal(K.platform('Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) Safari/604.1'), 'ios');
  assert.equal(K.platform('Mozilla/5.0 (iPad; CPU OS 17_0 like Mac OS X)'), 'ios');
  assert.equal(K.platform('Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/141'), 'desktop');
});

test('keyboard counts as open when the visual viewport lost a quarter of the height', () => {
  assert.equal(K.keyboardOpen(844, 844), false);
  assert.equal(K.keyboardOpen(844, 500), true);
  assert.equal(K.keyboardOpen(844, 700), false);
});

test('calendar swipe listeners detach before a disposed reference can be invoked', () => {
  const fs = require('node:fs'), vm = require('node:vm');
  const listeners = new Map();
  const element = {
    addEventListener(name, fn) { listeners.set(name, fn); },
    removeEventListener(name, fn) { if (listeners.get(name) === fn) listeners.delete(name); },
  };
  const root = { document: {} };
  vm.runInNewContext(fs.readFileSync(path.join(__dirname, '..', 'src/IPop.Web/wwwroot/js/ph-kit.js'), 'utf8'), { window: root, document: root.document });
  let calls = 0;
  root.ipop.phone.calendarSwipe(element, { invokeMethodAsync() { calls++; return Promise.resolve(); } });
  listeners.get('touchstart')({ touches: [{ clientX: 300, clientY: 0 }] });
  const pendingEnd = listeners.get('touchend');
  root.ipop.phone.calendarSwipeDispose(element);
  pendingEnd({ changedTouches: [{ clientX: 10, clientY: 0 }] });
  assert.equal(listeners.size, 0);
  assert.equal(calls, 0, 'an already queued touchend must not invoke a disposed .NET reference');
});

test('a swipe clears its click guard on the row that was swiped, after the gesture has ended', () => {
  const fs = require('node:fs'), vm = require('node:vm');
  const listeners = new Map(), timers = [], open = new Set();
  const row = {
    classList: { toggle: (c, on) => (on ? open.add(c) : open.delete(c)), remove: (...c) => c.forEach(x => open.delete(x)) },
    querySelector: () => ({ style: {} }),
    getBoundingClientRect: () => ({ width: 360 }),
  };
  const target = { closest: sel => (sel === '[data-swipe]' ? row : null) };
  const container = { addEventListener(name, fn) { listeners.set(name, fn); }, querySelectorAll: () => [row] };
  const root = { document: {} };
  vm.runInNewContext(fs.readFileSync(path.join(__dirname, '..', 'src/IPop.Web/wwwroot/js/ph-kit.js'), 'utf8'), { window: root, document: root.document, setTimeout: fn => timers.push(fn) });
  root.ipop.phone.swipeRows(container);
  listeners.get('pointerdown')({ pointerType: 'touch', target, clientX: 300, clientY: 0 });
  listeners.get('pointermove')({ clientX: 100, clientY: 0 });
  listeners.get('pointerup')({});
  assert.ok(open.has('sw-left'));
  timers.forEach(fn => fn()); // 350 ms later the gesture is long over
  let swallowed = false;
  listeners.get('click')({ target, stopPropagation: () => { swallowed = true; }, preventDefault() {} });
  assert.equal(swallowed, false, 'a later tap on the row is a real tap');
});

// ---- Wave 2 ----
test('long-press fires after 450 ms when the finger stayed put', () => {
  assert.equal(K.longPress(460, 3, 4), true);
  assert.equal(K.longPress(300, 0, 0), false, 'too short');
  assert.equal(K.longPress(800, 14, 0), false, 'moved: that was a scroll');
  assert.equal(K.longPress(800, 0, -12), false);
});

test('swipe on a row: left reveals the trailing actions, right the leading one', () => {
  assert.equal(K.swipeDecision(-90, 360), 'left');
  assert.equal(K.swipeDecision(90, 360), 'right');
  assert.equal(K.swipeDecision(-30, 360), null, 'under the threshold snaps back');
  assert.equal(K.swipeDecision(0, 0), null);
  assert.equal(K.swipeDecision(-110, 796), 'left', 'wide landscape rows: the threshold is capped at 96 px');
});

test('keyboard inset: what the on-screen keyboard covers of the layout viewport', () => {
  assert.equal(K.keyboardInset(844, 844, 0), 0);
  assert.equal(K.keyboardInset(844, 544, 0), 300, 'iOS: layout stays, visual viewport shrinks');
  assert.equal(K.keyboardInset(544, 544, 0), 0, 'Android resizes-content: nothing to add');
  assert.equal(K.keyboardInset(844, 860, 0), 0, 'never negative');
});
