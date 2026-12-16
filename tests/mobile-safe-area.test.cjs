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

/** Rule bodies by selector list, flattened out of the phone @media block (nested @media blocks included). */
function rules(source) {
  const inner = stripComments(source).trim();
  assert.ok(inner.startsWith(PHONE), 'safe-area.css is one phone @media block');
  const out = [];
  (function walk(body) {
    let i = 0;
    while (i < body.length) {
      const open = body.indexOf('{', i); if (open < 0) break;
      const head = body.slice(i, open).trim();
      let depth = 1, j = open + 1;
      while (depth && j < body.length) { if (body[j] === '{') depth++; else if (body[j] === '}') depth--; j++; }
      const inside = body.slice(open + 1, j - 1);
      if (head.startsWith('@media')) walk(inside); else out.push({ sel: head, decl: inside.trim() });
      i = j;
    }
  })(inner.slice(inner.indexOf('{') + 1, inner.lastIndexOf('}')));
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

test('safe-area.css is linked, versioned, and after the files whose phone sizes it adds to', () => {
  // Order only matters against the stylesheets that set the same properties on the same elements. Anything linked
  // after it (tailwind, a later module file) is not a problem for this test.
  const links = [...html.matchAll(/<link rel="stylesheet" href="([^"?]+)(\?v=[^"]+)?/g)].map(m => [m[1], m[2]]);
  const at = f => links.findIndex(l => l[0] === f);
  const me = at('css/mobile/safe-area.css');
  assert.ok(me >= 0, 'linked');
  assert.ok(links[me][1], 'carries ?v= (service worker serves a cached copy for an unchanged URL)');
  for (const dep of ['css/mobile/shell.css', 'css/mobile/chat.css', 'css/mobile/components.css', 'css/mobile/calls.css', 'css/mobile/notes.css',
    'css/mobile/phone-kit.css', 'css/modules/chat/video-gallery.css', 'css/modules/chat/polish-12.css', 'css/shell/christmas.css',
    'css/v6/notes.css', 'css/v6/calendar.css', 'css/v6/mail-editor.css', 'css/modules/hub-overlays.css', 'css/components/avatars.css', 'css/components/attachments.css'])
    assert.ok(at(dep) >= 0 && at(dep) < me, `${dep} is linked before safe-area.css`);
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

test('viewers and full-screen pages clear the status bar and the home indicator', () => {
  const r = rules(css).map(x => x.sel + '{' + x.decl).join('\n');
  for (const needle of ['.att-viewer.wa-gallery .av-bar', '.photo-viewer .photo-viewer-bar', '.hubx .hb-vtop', '.mail-preview-bar', '.nt-lbx .x',
    '.nt-board.nt-board-fs', '.nt-draw-fs-stage', '.modal-backdrop:has(.mtg-form) .modal-card', '.proj-workspace.pv2-ws.proj-fs'])
    assert.ok(r.includes(needle), needle);
});

test('Android/Chrome/desktop (inset 0) keep their sizes: additive insets only, no shorthand that resets colour or padding', () => {
  const free = new Set(['#app > .boot']);
  for (const { sel, decl } of rules(css)) {
    if (free.has(sel) || sel.includes('::before')) continue;
    for (const d of decl.split(';').map(x => x.trim()).filter(Boolean)) {
      const [prop, ...v] = d.split(':'); const val = v.join(':');
      assert.notEqual(prop.trim(), 'background', `${sel}: background shorthand resets the element's colour (Notes board, dark tokens)`);
      if (sel.includes('nt-board')) assert.notEqual(prop.trim(), 'background-image', `${sel}: the board has its own dot-grid background-image`);
      assert.notEqual(prop.trim(), 'padding', `${sel}: padding shorthand replaces the phone padding already set (use padding-top/-bottom)`);
      if (/^(padding-(top|bottom)|top|bottom|height)$/.test(prop.trim()))
        assert.match(val, /var\(--m-safe-[tb]\)/, `${sel} { ${d} } must be the existing value + the inset`);
    }
  }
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
