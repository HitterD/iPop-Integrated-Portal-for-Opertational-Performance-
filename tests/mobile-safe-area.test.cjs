// node --test tests/mobile-safe-area.test.cjs
// BIGIS 105: the installed iPhone app (black-translucent status bar, viewport-fit=cover) draws the page under the
// status bar and the home indicator. Bars that replace the topbar must carry the top inset themselves, and the
// splash must reach the bottom edge. env(safe-area-inset-*) is 0 on Android/Chrome/desktop, so none of this may
// leave the phone query. The behaviour itself was checked in WebKit with the insets simulated (see the PR).
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const WWW = path.join(__dirname, '..', 'src', 'IPop.Web', 'wwwroot');
const PHONE = '@media (max-width: 767px), (max-height: 500px) and (max-width: 932px) and (pointer: coarse)';
const css = fs.readFileSync(path.join(WWW, 'css', 'mobile', 'safe-area.css'), 'utf8').replace(/\r\n/g, '\n');
const html = fs.readFileSync(path.join(WWW, 'index.html'), 'utf8').replace(/\r\n/g, '\n');
const stripComments = s => s.replace(/\/\*[\s\S]*?\*\//g, '');

/** Rule bodies by selector list, flattened out of the single phone @media block. */
function rules(source) {
  const inner = stripComments(source).trim();
  assert.ok(inner.startsWith(PHONE), 'safe-area.css is one phone @media block');
  const body = inner.slice(inner.indexOf('{') + 1, inner.lastIndexOf('}'));
  const out = [];
  for (const m of body.matchAll(/([^{}]+)\{([^{}]*)\}/g)) out.push({ sel: m[1].trim(), decl: m[2].trim() });
  return out;
}

test('safe-area.css has nothing outside the phone query', () => {
  const inner = stripComments(css).trim();
  assert.ok(inner.startsWith(PHONE));
  assert.ok(inner.endsWith('}'));
  // exactly one top-level block: the braces opened by the @media close only at the very end
  let depth = 0;
  for (let i = 0; i < inner.length; i++) {
    if (inner[i] === '{') depth++;
    if (inner[i] === '}' && --depth === 0) assert.equal(i, inner.length - 1, 'second top-level block');
  }
});

test('safe-area.css is linked after every other app stylesheet (only the tailwind utility build follows)', () => {
  const links = [...html.matchAll(/<link rel="stylesheet" href="([^"?]+)/g)].map(m => m[1]).filter(h => h !== 'css/core/tailwind.css');
  assert.equal(links[links.length - 1], 'css/mobile/safe-area.css');
  assert.match(html, /css\/mobile\/safe-area\.css\?v=/);
});

test('chat headers that replace the topbar carry the top inset (open chat, global drawer, side panels)', () => {
  const r = rules(css);
  for (const cls of ['.conv-header', '.cgd-header', '.panel-header']) {
    const pad = r.find(x => x.sel.split(',').some(s => s.trim() === `.chat-area ${cls}`) && /padding-top:\s*var\(--m-safe-t\)/.test(x.decl));
    assert.ok(pad, `${cls} padding-top: var(--m-safe-t)`);
    const h = r.find(x => x.sel.split(',').some(s => s.trim() === `.chat-area ${cls}`) && /height:\s*calc\(56px \+ var\(--m-safe-t\)\)/.test(x.decl));
    assert.ok(h, `${cls} grows by the inset`);
  }
});

test('the chat hides its topbar on a phone, which is why the header above needs the inset', () => {
  const chat = fs.readFileSync(path.join(WWW, 'css', 'mobile', 'chat.css'), 'utf8');
  assert.match(chat, /chat-area\.m-detail\) > \.topbar \{ display: none; \}/);
});

test('full-screen viewers clear the status bar and the home indicator', () => {
  const r = rules(css).map(x => x.sel + '{' + x.decl).join('\n');
  for (const needle of ['.att-viewer .av-bar', '.photo-viewer .photo-viewer-bar', '.hubx .hb-vtop', '.lb-filmstrip', '.nt-board.nt-board-fs'])
    assert.ok(r.includes(needle), needle);
  assert.match(r, /--m-safe-t/);
  assert.match(r, /--m-safe-b/);
});

test('every inset in safe-area.css goes through --m-safe-t / --m-safe-b (one place to simulate or change)', () => {
  assert.doesNotMatch(stripComments(css), /env\(/);
});

test('splash: covers the screen and the page behind it is the splash colour while it shows', () => {
  const boot = rules(css).find(x => x.sel === '#app > .boot');
  assert.ok(boot, '#app > .boot rule');
  assert.match(boot.decl, /min-height:\s*max\(100vh, 100lvh, var\(--boot-h, 0px\)\)/);
  assert.match(html, /html\.ipop-boot, html\.ipop-boot body \{ background: #123528; \}/);
  assert.match(html, /classList\.add\("ipop-boot"\)/);
  assert.match(html, /classList\.remove\("ipop-boot"\)/);
  // before the stylesheets, so the first paint already has it
  assert.ok(html.indexOf('ipop-boot') < html.indexOf('css/core/tokens.css'));
});

test('splash colour matches the PWA manifest background', () => {
  const manifest = JSON.parse(fs.readFileSync(path.join(WWW, 'manifest.webmanifest'), 'utf8'));
  assert.equal(manifest.background_color.toLowerCase(), '#123528');
});
