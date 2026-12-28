// node tests/directory-phone.test.cjs — the phone A–Z rail jumps straight to a letter; a new letter replaces the old one.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const file = path.join(__dirname, '..', 'src', 'IPop.Web', 'wwwroot', 'js', 'directory-phone.js');
const load = () => import('data:text/javascript;base64,' + fs.readFileSync(file).toString('base64'));

// A scroller 100 px below the page top whose list starts 200 px into the scrolled content.
function screen(letters) {
  const box = { scrollTop: 0, style: {}, getBoundingClientRect: () => ({ top: 100 }) };
  const list = { dataset: { letters }, getBoundingClientRect: () => ({ top: 100 + 200 - box.scrollTop }) };
  return { box, list };
}

test('F then Z ends at Z, and nothing runs afterwards that could pull the list back to F', async () => {
  const { jump } = await load();
  let frames = 0;
  globalThis.requestAnimationFrame = () => { frames++; return 0; };
  const { box, list } = screen('A:0;F:640;Z:5000;');
  jump(box, list, 'F');
  assert.equal(box.scrollTop, 840);
  jump(box, list, 'Z');
  assert.equal(box.scrollTop, 5200);
  assert.equal(frames, 0, 'no correction loop is queued');
  assert.equal(box.style.overflowY, '', 'the list scrolls again');
});

test('a letter nobody has goes to the letter before it', async () => {
  const { jump, offsets, target } = await load();
  const { box, list } = screen('B:0;F:640;');
  jump(box, list, 'Q');
  assert.equal(box.scrollTop, 840);
  assert.equal(target(offsets(list.dataset.letters), 'A'), 0);
  assert.equal(target(offsets(''), 'A'), null);
});
