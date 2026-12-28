const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

// dash-count.js against a tiny fake page: enough DOM for the numbers and the "is someone here" check.
function page({ reduced = true, hover = false, focus = false } = {}) {
  const nums = [];
  const card = { matches: () => hover, querySelector: () => (focus ? {} : null) };
  const host = { querySelectorAll: () => nums, querySelector: () => card };
  const frames = [];
  const document = { hidden: false, body: {}, activeElement: null, querySelector: () => host, addEventListener() {}, removeEventListener() {} };
  const window = {};
  let now = 0;
  vm.runInNewContext(fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot/js/dash-count.js'), 'utf8'), {
    window, document, setTimeout, performance: { now: () => now },
    matchMedia: q => ({ matches: q.includes('reduced-motion') ? reduced : true }),
    requestAnimationFrame: f => frames.push(f),
  });
  return { window, nums, run: ms => { now += ms; frames.splice(0).forEach(f => f(now)); }, add: v => { const el = { dataset: { count: String(v) }, textContent: '' }; nums.push(el); return el; } };
}

test('reduced motion sets numbers at once, including zero and a later change', () => {
  const p = page(), a = p.add(0), b = p.add(12);
  p.window.ipopDashCount();
  assert.equal(a.textContent, 0); assert.equal(b.textContent, 12);
  b.dataset.count = '9'; p.window.ipopDashCount();
  assert.equal(b.textContent, 9);
});

test('a changed number rolls from the old value and ends on the new one within 250 ms', () => {
  const p = page({ reduced: false }), el = p.add(4);
  p.window.ipopDashCount(); p.run(250);
  assert.equal(el.textContent, 4);
  el.dataset.count = '8'; p.window.ipopDashCount();
  assert.equal(el.textContent, 4);
  p.run(100); assert.ok(el.textContent > 4 && el.textContent <= 8);
  p.run(150); assert.equal(el.textContent, 8);
});

test('rows are held only while the pointer or the keyboard is in the card', () => {
  assert.equal(page().window.ipopDash.busy('att'), false);
  assert.equal(page({ hover: true }).window.ipopDash.busy('att'), true);
  assert.equal(page({ focus: true }).window.ipopDash.busy('att'), true);
});
