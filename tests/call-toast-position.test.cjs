// The "Switched to X" toast sits just under the call / meeting header (owner decision, ui/calls-mobile), above the call
// screen (z-index > 1200) and never on the controls: css/v6/call-audio.css. Positions measured in a real browser are in the PR.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const css = fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot/css/v6/call-audio.css'), 'utf8');
const rules = [...css.matchAll(/(body:has\([^{]*\)\s*\.toast-host)\s*\{([^}]*)\}/g)].map(m => ({ sel: m[1], body: m[2] }));

test('toast host rules for the call screen and the meeting room exist', () => {
  assert.ok(rules.some(r => r.sel.includes('m-call-full')));
  assert.ok(rules.some(r => r.sel.includes('mr-meet')));
});

test('they pin the toast under the header, honour the status-bar inset, and never anchor it to the bottom (controls)', () => {
  for (const r of rules.filter(r => /top\s*:/.test(r.body) || /bottom\s*:/.test(r.body))) {
    assert.match(r.body, /top:\s*calc\(var\(--m-safe-t\)\s*\+\s*60px\)\s*!important/, r.sel);
    assert.match(r.body, /bottom:\s*auto\s*!important/, r.sel);
    assert.match(r.body, /z-index:\s*12[5-9]\d|z-index:\s*1[3-9]\d\d/, r.sel + ' must sit above the call screen (1200)');
  }
  assert.ok(!/toast-host\s*\{[^}]*bottom:\s*calc\(/.test(css), 'no toast rule may anchor to the bottom');
});

test('landscape keeps the toast clear of the control rail', () => {
  assert.match(css, /toast-host\s*\{\s*right:\s*calc\(var\(--m-safe-r\)\s*\+\s*84px\)/);
  assert.match(css, /toast-host\s*\{\s*right:\s*calc\(var\(--m-safe-r\)\s*\+\s*76px\)/);
});
