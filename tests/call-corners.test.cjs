// My own camera on the full 1:1 video screen (js/call-corners.js, mockup call-video-ui-polish A2): a drop snaps to the
// corner of the quarter it lands in, arrow keys step to the neighbouring corner, only the four corners are stored.
const test = require('node:test');
const assert = require('node:assert/strict');
const C = require('../src/IPop.Web/wwwroot/js/call-corners.js');

const stage = { left: 0, top: 0, right: 1440, bottom: 900 };

test('a drop lands in the corner of its quarter', () => {
  assert.equal(C.nearest(stage, 100, 100), 'tl');
  assert.equal(C.nearest(stage, 1300, 120), 'tr');
  assert.equal(C.nearest(stage, 200, 800), 'bl');
  assert.equal(C.nearest(stage, 1400, 899), 'br');
  assert.equal(C.nearest(stage, 720, 450), 'br');   // exactly the centre: bottom right (the default)
});

test('arrow keys move to the neighbouring corner and stop at the edges', () => {
  assert.equal(C.keyCorner('br', 'ArrowLeft'), 'bl');
  assert.equal(C.keyCorner('bl', 'ArrowLeft'), 'bl');
  assert.equal(C.keyCorner('bl', 'ArrowUp'), 'tl');
  assert.equal(C.keyCorner('tl', 'ArrowRight'), 'tr');
  assert.equal(C.keyCorner('tr', 'ArrowDown'), 'br');
  assert.equal(C.keyCorner('tr', 'Enter'), 'tr');
});

test('only the four corners are valid saved values', () => {
  for (const c of ['tl', 'tr', 'bl', 'br']) assert.ok(C.valid(c));
  for (const c of [null, '', 'tm', 'BR', '{"x":1}']) assert.ok(!C.valid(c));
  assert.equal(C.KEY, 'ipop.call.selfCorner.v1');
  assert.equal(C.SHARE_KEY, 'ipop.call.shareCorner.v1');   // the camera group on a shared screen keeps its own corner
});
