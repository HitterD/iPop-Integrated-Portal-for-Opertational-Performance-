// The Dashboard layout and other modules share one global stylesheet set, so a class name used twice breaks both pages:
// PR #195 added a bare `.leave { height: 0 }` that hid the End call button of the floating call window, and PR #198's
// `.dx-hero` centred the Dashboard hero. Dashboard rules stay inside its own names, and nobody else styles those names.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const CSS = path.join(__dirname, '../src/IPop.Web/wwwroot/css');
const LAYOUT = { 'v6/dashboard-v2.css': 'Work-first layout', 'mobile/dashboard.css': 'Work-first phone' };
const OWN = /\.(dw(?![\w])|dw-[\w-]+|dashx(-[\w-]+)?|m-dx(-sk)?|m-dash[\w-]*|mx-(att|sq|do|all|slim))(?![\w-])/;
const PRIVATE = /\.(dashx(-[\w-]+)?|m-dx(-sk)?|mx-(att|sq|do|all|slim))(?![\w-])/;

const read = f => fs.readFileSync(path.join(CSS, f), 'utf8');
const strip = t => t.replace(/\/\*[\s\S]*?\*\//g, '');
const selectors = t => [...strip(t).matchAll(/([^{};]+)\{/g)].map(m => m[1].trim())
  .filter(s => s && !s.startsWith('@') && !/^(from|to|\d+%)/.test(s))
  .flatMap(s => s.split(/,(?![^(]*\))/)).map(s => s.trim());

for (const [file, mark] of Object.entries(LAYOUT)) {
  test(`${file}: every layout rule is limited to Dashboard class names`, () => {
    const text = read(file), at = text.indexOf(mark);
    assert.ok(at > 0, 'layout section found');
    const list = selectors(text.slice(text.indexOf('*/', at) + 2));
    assert.ok(list.length > 40, `${list.length} selectors read`);
    assert.deepEqual(list.filter(s => !OWN.test(s)), []);
  });
}

test('no other stylesheet uses the Dashboard layout class names', () => {
  const others = fs.readdirSync(CSS, { recursive: true }).map(f => f.replaceAll('\\', '/')).filter(f => f.endsWith('.css') && !(f in LAYOUT));
  assert.deepEqual(others.flatMap(f => selectors(read(f)).filter(s => PRIVATE.test(s)).map(s => `${f}: ${s}`)), []);
});
