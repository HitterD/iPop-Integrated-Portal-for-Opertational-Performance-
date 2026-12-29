// Mail recipients line (QA 3): show as many WHOLE items (names / group chips, each capped by CSS) as fit on
// one line, then "+N". Never squeeze every chip to "SJ…".
const test = require('node:test');
const assert = require('node:assert/strict');
const { fitCount } = require('../src/IPop.Web/wwwroot/js/mail-fit.js');

test('everything fits: no +N needed', () => {
  assert.equal(fitCount({ available: 400, widths: [30, 100, 100], gap: 4, moreWidth: 30 }), 3);
});

test('keeps whole items and leaves room for +N', () => {
  // you(30) + 4 + chip(100) + 4 + chip(100) = 238; + 4 + more(30) = 272 <= 280; a third chip would not fit.
  assert.equal(fitCount({ available: 280, widths: [30, 100, 100, 100, 100], gap: 4, moreWidth: 30 }), 3);
  assert.equal(fitCount({ available: 271, widths: [30, 100, 100, 100, 100], gap: 4, moreWidth: 30 }), 2);
});

test('the last item may fit exactly without +N even when +N would not', () => {
  assert.equal(fitCount({ available: 238, widths: [30, 100, 100], gap: 4, moreWidth: 30 }), 3);
});

test('at least one item, even on a very narrow line', () => {
  assert.equal(fitCount({ available: 10, widths: [200, 100], gap: 4, moreWidth: 30 }), 1);
  assert.equal(fitCount({ available: 0, widths: [], gap: 4, moreWidth: 30 }), 0);
});

test('bad measurements fall back to one item', () => {
  assert.equal(fitCount({ available: NaN, widths: [30, 100], gap: 4, moreWidth: 30 }), 1);
});

// Attachment names: long ones are cut in the middle so the end and the extension stay in view.
const { middle } = require('../src/IPop.Web/wwwroot/js/mail-fit.js');
const upTo = n => t => t.length <= n;

test('a name that fits is left alone', () => {
  assert.equal(middle('Ringkasan.docx', upTo(40)), 'Ringkasan.docx');
});

test('a long name keeps its beginning, its last words and the extension', () => {
  const name = '11. UPTIME INFRASTRUCTURE - Laporan Ketersediaan Server dan Listrik November 2026 (revisi 2).pdf';
  const out = middle(name, upTo(60));
  assert.ok(out.length <= 60 && out.length > 50, out);
  assert.match(out, /^11\. UPTIME INFRA.*….*\(revisi 2\)\.pdf$/);
});

test('a long name without spaces still ends with its extension', () => {
  const out = middle('a'.repeat(200) + '.xlsx', upTo(50));
  assert.ok(out.length <= 50);
  assert.match(out, /^a+…a+\.xlsx$/);
});
