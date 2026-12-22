// Phone toasts are fixed with left/right 10px (css/mobile/motion.css). The host keeps width:100% from
// components/overlays.css unless that query resets it, which pushed every toast 10px off the right edge.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const css = fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot/css/mobile/motion.css'), 'utf8');

test('the phone toast host sizes itself from its left and right insets', () => {
  const rule = css.match(/^\s*\.toast-host\s*\{([^}]*)\}/m);
  assert.ok(rule, 'phone .toast-host rule exists');
  assert.match(rule[1], /left:\s*10px/);
  assert.match(rule[1], /right:\s*10px/);
  assert.match(rule[1], /(?<![-\w])width:\s*auto\s*;/);
});
