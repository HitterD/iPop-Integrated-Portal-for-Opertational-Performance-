// Geometry of the minimized meeting window (js/meeting-float.js, mockup meeting-better 05-07):
// corners inside the safe box, drag limits, drop = corner or edge tab, arrow keys, saved state.
const test = require('node:test');
const assert = require('node:assert/strict');
const F = require('../src/IPop.Web/wwwroot/js/meeting-float.js');

// Desktop 1440 x 900 with a 64 px top bar; phone 390 x 844 under a 99 px status bar + header, above an 90 px tab bar.
const desk = { left: 0, top: 64, right: 1440, bottom: 900 };
const phone = { left: 0, top: 99, right: 390, bottom: 754 };

test('corners keep the gap to the safe box on every side', () => {
  assert.deepEqual(F.cornerPos(desk, 320, 200, 20, 'br'), { x: 1100, y: 680 });
  assert.deepEqual(F.cornerPos(desk, 320, 200, 20, 'tl'), { x: 20, y: 84 });     // under the top bar
  assert.deepEqual(F.cornerPos(phone, 150, 212, 12, 'bl'), { x: 12, y: 530 });   // above the tab bar
  assert.deepEqual(F.cornerPos(phone, 150, 212, 12, 'tr'), { x: 228, y: 111 });
});

test('a box smaller than the window keeps its top-left (controls) on screen', () => {
  const tiny = { left: 0, top: 40, right: 200, bottom: 150 };
  const p = F.cornerPos(tiny, 252, 150, 12, 'br');
  assert.ok(p.x >= 0 && p.y >= 40);
});

test('the nearest corner follows the window centre', () => {
  assert.equal(F.nearestCorner(desk, 100, 100, 320, 200), 'tl');
  assert.equal(F.nearestCorner(desk, 1000, 100, 320, 200), 'tr');
  assert.equal(F.nearestCorner(desk, 100, 700, 320, 200), 'bl');
  assert.equal(F.nearestCorner(phone, 230, 500, 150, 212), 'br');
});

test('dragging never covers the top bar or the tab bar but may slide past the sides', () => {
  assert.equal(F.dragPos(desk, 320, 200, 500, -50).y, 64);
  assert.equal(F.dragPos(phone, 150, 212, 100, 900).y, 754 - 212);
  assert.equal(F.dragPos(desk, 320, 200, -1000, 300).x, -192);   // at most 60 % off the left
  assert.equal(F.dragPos(desk, 320, 200, 5000, 300).x, 1440 - 128);
});

test('drop: past a side becomes the edge tab, otherwise snaps to a corner', () => {
  assert.deepEqual(F.dropState(desk, 320, 200, 600, 100), { corner: 'tr' });
  assert.deepEqual(F.dropState(desk, 320, 200, 1300, 400), { peek: 'r', y: (500 - 64) / 836 });
  const left = F.dropState(phone, 150, 212, -60, 300);
  assert.equal(left.peek, 'l');
  assert.deepEqual(F.dropState(desk, 320, 200, -50, 700), { corner: 'bl' });   // a little past is still a corner
});

test('the edge tab sits flush with the side and inside the safe box', () => {
  assert.deepEqual(F.peekPos(desk, 44, 84, 'r', 0.5), { x: 1396, y: 64 + 418 - 42 });
  assert.deepEqual(F.peekPos(phone, 44, 84, 'l', 0), { x: 0, y: 99 });
  assert.deepEqual(F.peekPos(phone, 44, 84, 'l', 1), { x: 0, y: 754 - 84 });
});

test('arrow keys move between corners, hide to the edge and come back', () => {
  let s = { corner: 'br' };
  s = F.keyState(s, 'ArrowUp'); assert.deepEqual(s, { corner: 'tr' });
  s = F.keyState(s, 'ArrowLeft'); assert.deepEqual(s, { corner: 'tl' });
  s = F.keyState(s, 'ArrowDown'); assert.deepEqual(s, { corner: 'bl' });
  s = F.keyState(s, 'ArrowLeft'); assert.deepEqual(s, { peek: 'l', y: 1 });
  assert.deepEqual(F.keyState(s, 'ArrowLeft'), s);                       // already hidden
  s = F.keyState(s, 'ArrowRight'); assert.deepEqual(s, { corner: 'bl' });
  assert.deepEqual(F.keyState({ corner: 'tr' }, 'ArrowRight'), { peek: 'r', y: 0 });
  assert.deepEqual(F.keyState({ corner: 'tr' }, 'Enter'), { corner: 'tr' });
});

test('a saved state is validated before use', () => {
  assert.deepEqual(F.validState(null), { corner: 'br' });
  assert.deepEqual(F.validState({ corner: 'middle' }), { corner: 'br' });
  assert.deepEqual(F.validState({ corner: 'tl', extra: 1 }), { corner: 'tl' });
  assert.deepEqual(F.validState({ peek: 'r', y: 7 }), { peek: 'r', y: 1 });
  assert.deepEqual(F.validState({ peek: 'x', y: 0.5 }), { corner: 'br' });
  assert.deepEqual(F.validState({ peek: 'l', y: NaN }), { corner: 'br' });
});

// An open dialog, drawer or sheet must cover the window (review PR #89): every one listed here either carries
// aria-modal="true" (matched generically) or its backdrop/root class is named in the z-index rule.
const fs = require('node:fs');
const path = require('node:path');
const web = p => fs.readFileSync(path.join(__dirname, '../src/IPop.Web', p), 'utf8');
const rule = (() => {
  const css = web('wwwroot/css/v6/meeting-float.css');
  const m = css.match(/body:has\(([\s\S]*?)\)\s*\.mx-float\s*\{\s*z-index:\s*60;/);
  assert.ok(m, 'the drop-under rule exists');
  return m[1];
})();

test('the drop-under rule matches generic modals and never the hidden meeting view', () => {
  assert.match(rule, /\[aria-modal="true"\]/);
  assert.match(rule, /dialog\[open\]/);
  assert.match(rule, /:not\(\.mr-meet, \.mr-meet \*\)/);
});

for (const [file, cls] of [
  ['Pages/Calendar.razor', 'cal-drawer'],
  ['Components/CalendarSettingsSheet.razor', 'cs-sheet'],
  ['Components/HubUi/HubViewer.razor', 'hb-viewer'],
  ['Components/HubUi/HubDialog.razor', 'hb-scrim'],
  ['Components/HubUi/HubNewTopic.razor', 'hb-scrim'],
  ['Components/AddressBookDialog.razor', 'ab-backdrop'],
  ['Components/ConfirmHost.razor', 'confirm-backdrop'],
  ['Components/Phone/BottomSheet.razor', 'ph-scrim'],
  ['Components/Mail/MailComposer.razor', 'outlook-composer'],
  ['Components/Modal.razor', 'modal-card'],
]) {
  test(`${cls} (${file}) covers the floating window`, () => {
    const src = web(file);
    assert.ok(src.includes(cls), `${file} still renders .${cls}`);
    const generic = /aria-modal="true"/.test(src);
    const named = new RegExp(`\\.${cls}\\b`).test(rule);
    assert.ok(generic || named, `${cls}: needs aria-modal="true" or a named entry in meeting-float.css`);
  });
}

test('the open mail composer counts, the minimized one does not', () => {
  assert.match(rule, /\.outlook-composer:not\(\.minimized\)/);
  assert.match(web('Components/Mail/MailComposer.razor'), /ComposerDockState\.Minimized => "minimized"/);
});
