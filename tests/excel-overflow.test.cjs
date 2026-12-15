// P-5 (audit item 62): left-aligned, non-wrapped text spills into empty neighbours and stops at the first filled cell.
const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');
const eo = require(path.join(__dirname, '..', 'src', 'IPop.Web', 'wwwroot', 'js', 'excel-overflow.js'));

const cell = (row, left, width, text, over = {}) => ({ row, left, width, text, nowrap: true, align: 'left', textWidth: Math.max(width, text.length * 8), ...over });

test('text spills across empty neighbours up to the next filled cell', () => {
  const a = cell(1, 0, 40, 'Employee Name');          // 104px of text
  const plan = eo.planSpill([a, cell(1, 40, 40, ''), cell(1, 80, 40, ''), cell(1, 120, 40, 'x')], 500);
  assert.equal(plan.get(a), 104 - 40);
  const b = cell(2, 0, 40, 'Employee Name');
  assert.equal(eo.planSpill([b, cell(2, 40, 30, 'x')], 500).has(b), false, 'a filled neighbour blocks the spill');
});

test('spill is capped by the room to the last rendered column', () => {
  const a = cell(1, 0, 40, 'a very long sentence indeed');
  const plan = eo.planSpill([a, cell(1, 40, 40, '')], 100);
  assert.equal(plan.get(a), 100 - 40);
});

test('wrapped, centred, right-aligned, empty and fitting cells never spill', () => {
  const rows = [
    cell(1, 0, 40, 'long wrapped text here', { nowrap: false }),
    cell(2, 0, 40, 'long centred text here', { align: 'center' }),
    cell(3, 0, 40, 'long right text here', { align: 'right' }),
    cell(4, 0, 40, ''),
    cell(5, 0, 400, 'fits'),
  ];
  assert.equal(eo.planSpill(rows, 1000).size, 0);
});

test('alignOf reads the flex or text alignment Radzen writes', () => {
  assert.equal(eo.alignOf({ justifyContent: 'center' }), 'center');
  assert.equal(eo.alignOf({ justifyContent: 'flex-end' }), 'right');
  assert.equal(eo.alignOf({ textAlign: 'right' }), 'right');
  assert.equal(eo.alignOf({}), 'left');
});
