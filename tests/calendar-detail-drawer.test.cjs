// BIGIS 203: the Calendar drawer's meeting detail must be able to scroll. Cheap static guard for what the browser test
// (calendar-detail-scroll.browser.cjs) proves in Chromium: .mk-detail must not shrink inside the drawer's column body,
// and the footer link lives in the sticky .cal-mdetail-foot.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const read = p => fs.readFileSync(p, 'utf8');

const kit = read('src/IPop.Web/wwwroot/css/v6/meeting-kit.css');
const cal = read('src/IPop.Web/wwwroot/css/v6/calendar.css');
const razor = read('src/IPop.Web/Pages/Calendar.razor');
const rule = (css, sel) => (css.match(new RegExp(sel.replace(/[.*+?^${}()|[\]\\>]/g, '\\$&') + '\\s*\\{([^}]*)\\}')) || [])[1] || '';

test('the shared detail keeps its full height in the drawer body, without becoming a scroll container', () => {
  const r = rule(kit, '.cal-mdetail > .mk-detail');
  assert.match(r, /flex:\s*none/, 'flex:none, or overflow:hidden makes its min-height 0 and it shrinks to the drawer');
  assert.match(r, /overflow:\s*clip/, 'overflow:clip keeps the rounded clip, hidden would make it a scroll container and break sticky');
});

test('the answer band and the footer stick to the drawer body', () => {
  assert.match(rule(kit, '.cal-mdetail .mk-detail .band'), /position:\s*sticky/);
  assert.match(rule(kit, '.cal-mdetail-foot'), /position:\s*sticky/);
});

test('Open in Chat / Open in Calls sit in the footer wrapper', () => {
  assert.match(razor, /class="cal-mdetail-foot"/);
  assert.match(razor, /cal-mdetail-foot">[\s\S]*Open in Chat[\s\S]*Open in Calls/);
});

test('calendar.css stays under the 800-line limit', () => {
  const lines = cal.replace(/\r?\n$/, '').split('\n').length;
  assert.ok(lines <= 799, `calendar.css has ${lines} lines`);
});
