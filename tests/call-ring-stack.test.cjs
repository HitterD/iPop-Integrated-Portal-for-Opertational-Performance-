// Banners and toasts never sit on the buttons of a ring card (a released meeting invitation covered Accept of a 1:1 call).
// Positions measured in a real browser are in the PR.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const css = fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot/css/v6/meeting-settings.css'), 'utf8');

test('on a computer the stack hangs under every ring card, not only a meeting ring', () => {
  assert.match(css, /\.callx-incoming\s*\{\s*anchor-name:\s*--callx-ring/);
  assert.match(css, /body:has\(\.callx-incoming\) \.float-stack[^{]*\{[^}]*top:\s*calc\(anchor\(--callx-ring bottom/);
  assert.doesNotMatch(css, /:has\(\.callx-incoming\.callx-meeting\)/);
});

test('an anchor must come before what hangs on it: the call overlay is rendered before the stack', () => {
  const layout = fs.readFileSync(path.join(__dirname, '../src/IPop.Web/Layout/MainLayout.razor'), 'utf8');
  assert.ok(layout.indexOf('GlobalCallOverlay') > 0 && layout.indexOf('GlobalCallOverlay') < layout.indexOf('class="float-stack"'));
});

test('on a phone the full-screen ring hides banners and chat popups, never toasts', () => {
  const rule = css.match(/body:has\(\.callx-incoming\) \.float-stack > :is\(([^)]*)\)\s*\{\s*visibility:\s*hidden/);
  assert.ok(rule);
  assert.doesNotMatch(rule[1], /toast/);
});
