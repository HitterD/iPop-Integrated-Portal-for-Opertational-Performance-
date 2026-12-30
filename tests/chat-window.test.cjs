// node --test tests/chat-window.test.cjs — pure sliding-window trigger math (wwwroot/js/chat-window.js).
const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');
const W = require(path.join(__dirname, '..', 'src', 'IPop.Web', 'wwwroot', 'js', 'chat-window.js'));

test('stays idle while viewport sits safely inside rendered band', () => {
  const act = W.computeWindowAction({
    top: 2200,
    clientHeight: 700,
    scrollHeight: 8000,
    winStart: 100,
    winEnd: 184,
    total: 400,
    bandTop: 1000,
    bandBottom: 5500,
    triggerUpY: 1800,
    triggerDownY: 4200,
  });
  assert.equal(act, null);
});

test('triggers incremental shift up and down near band edges', () => {
  const up = W.computeWindowAction({
    top: 1600, clientHeight: 700, scrollHeight: 8000,
    winStart: 100, winEnd: 700, total: 900,
    bandTop: 1000, bandBottom: 5500, triggerUpY: 1800, triggerDownY: 4200,
  });
  assert.deepEqual(up, { kind: 'shift', dir: -1, step: W.DEFAULT_STEP });

  const down = W.computeWindowAction({
    top: 3600, clientHeight: 700, scrollHeight: 8000,
    winStart: 100, winEnd: 700, total: 900,
    bandTop: 1000, bandBottom: 5500, triggerUpY: 1800, triggerDownY: 4200,
  });
  assert.deepEqual(down, { kind: 'shift', dir: 1, step: W.DEFAULT_STEP });
});

test('does not shift past start=0 or end=total', () => {
  assert.equal(W.computeWindowAction({
    top: 0, clientHeight: 700, scrollHeight: 4000,
    winStart: 0, winEnd: 84, total: 400,
    bandTop: 0, bandBottom: 3000, triggerUpY: 800, triggerDownY: 2200,
  }), null);

  assert.equal(W.computeWindowAction({
    top: 3300, clientHeight: 700, scrollHeight: 4000,
    winStart: 316, winEnd: 400, total: 400,
    bandTop: 1000, bandBottom: 4000, triggerUpY: 1800, triggerDownY: 3200,
  }), null);
});

test('jumps proportionally when scrolled deep into top or bottom spacer', () => {
  const jumpTop = W.computeWindowAction({
    top: 200, clientHeight: 700, scrollHeight: 20000,
    winStart: 200, winEnd: 284, total: 400,
    bandTop: 10000, bandBottom: 15000, triggerUpY: 11000, triggerDownY: 14000,
  });
  assert.equal(jumpTop.kind, 'jump');
  assert.equal(jumpTop.targetIndex, 4);

  const jumpBottom = W.computeWindowAction({
    top: 18000, clientHeight: 700, scrollHeight: 20000,
    winStart: 100, winEnd: 184, total: 400,
    bandTop: 5000, bandBottom: 10000, triggerUpY: 6000, triggerDownY: 9000,
  });
  assert.equal(jumpBottom.kind, 'jump');
  assert.ok(jumpBottom.targetIndex >= 350 && jumpBottom.targetIndex < 400);
});

test('a shorter list (phone keyboard) keeps only a reader who was at the newest message', () => {
  assert.equal(W.keepsNewest(0, 582, 280), true);
  assert.equal(W.keepsNewest(600, 582, 280), false, 'reading history: stay there');
  assert.equal(W.keepsNewest(0, 280, 582), false, 'keyboard closed: nothing to do');
});
