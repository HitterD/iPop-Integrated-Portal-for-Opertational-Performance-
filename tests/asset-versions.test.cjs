// Static assets that index.html loads with ?v= are served stale-while-revalidate by the service worker (sw.js):
// a returning browser keeps running the cached copy under the same URL, even after a deploy changed the file.
// BIGIS 66: PR #22 changed ipop.js but kept ?v=20261214-b50; the browser ran the OLD ipop.js with the NEW
// mail-attach.js ("ipop.mailSplitDrop is not a function"), and dropping a file silently did nothing.
//
// Files the Blazor app imports as ES modules from C# ("./js/files.js?v=…" in .cs/.razor) are pinned the same way.
// tests/asset-versions.json pins [?v=, content hash] per asset. Change an asset => bump its ?v= in index.html,
// then `node tests/asset-versions.test.cjs --update`. The update refuses while a changed asset keeps its ?v=.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');

const WWW = path.join(__dirname, '../src/IPop.Web/wwwroot');
const MANIFEST = path.join(__dirname, 'asset-versions.json');
const TEXT = /\.(js|css|json|svg|html)$/i;

function current() {
  // index.html plus the static public pages (about.html, privacy.html) that link css/public-pages.css?v=.
  const html = ['index.html', 'about.html', 'privacy.html'].map(f => fs.readFileSync(path.join(WWW, f), 'utf8')).join('\n');
  const out = {};
  for (const m of html.matchAll(/(?:href|src)="((?!https?:|\/\/)[^"?]+)\?v=([^"]+)"/g)) {
    const rel = m[1].replace(/^\//, '');   // the public pages use absolute /css/... urls
    const file = path.join(WWW, rel);
    if (!fs.existsSync(file)) continue;
    let bytes = fs.readFileSync(file);
    if (TEXT.test(rel)) bytes = Buffer.from(bytes.toString('utf8').replace(/\r\n/g, '\n'));
    out[rel] = [m[2], crypto.createHash('sha256').update(bytes).digest('hex').slice(0, 16)];
  }
  for (const [rel, v] of dynamicImports()) {
    const file = path.join(WWW, rel);
    if (out[rel] || !fs.existsSync(file)) continue;
    const bytes = Buffer.from(fs.readFileSync(file, 'utf8').replace(/\r\n/g, '\n'));
    out[rel] = [v, crypto.createHash('sha256').update(bytes).digest('hex').slice(0, 16)];
  }
  return out;
}

// "./js/files-fast.js?v=20261217-review" inside a C# or Razor string: a module loaded with import() by JS interop.
function dynamicImports() {
  const found = new Map();
  const walk = dir => {
    for (const e of fs.readdirSync(dir, { withFileTypes: true })) {
      if (e.isDirectory()) { if (!['bin', 'obj', 'wwwroot', 'node_modules'].includes(e.name)) walk(path.join(dir, e.name)); continue; }
      if (!/\.(cs|razor)$/i.test(e.name)) continue;
      const text = fs.readFileSync(path.join(dir, e.name), 'utf8');
      for (const m of text.matchAll(/"\.\/(js\/[^"?]+)\?v=([^"]+)"/g)) if (!found.has(m[1])) found.set(m[1], m[2]);
      // "img/rooms.svg?v=…": a sprite that a component pins itself (RoomArt.razor).
      for (const m of text.matchAll(/"(img\/[^"?]+\.svg)\?v=([^"#]+)"/g)) if (!found.has(m[1])) found.set(m[1], m[2]);
    }
  };
  walk(path.join(__dirname, '../src/IPop.Web'));
  return found;
}

function problems(now, pinned) {
  const bad = [];
  for (const [file, [v, sha]] of Object.entries(now)) {
    const was = pinned[file];
    if (!was) bad.push(`${file}: not in asset-versions.json`);
    else if (was[1] !== sha && was[0] === v) bad.push(`${file}: content changed but ?v=${v} did not. Bump it in index.html (the service worker serves the cached copy for an unchanged ?v=).`);
    else if (was[0] !== v || was[1] !== sha) bad.push(`${file}: asset-versions.json is out of date`);
  }
  for (const file of Object.keys(pinned)) if (!now[file]) bad.push(`${file}: no longer loaded with ?v= by index.html`);
  return bad;
}

if (process.argv.includes('--update')) {
  const now = current();
  const pinned = fs.existsSync(MANIFEST) ? JSON.parse(fs.readFileSync(MANIFEST, 'utf8')) : {};
  const unbumped = problems(now, pinned).filter(p => p.includes('did not'));
  if (unbumped.length) { console.error(unbumped.join('\n')); process.exit(1); }
  const keys = Object.keys(now).sort();
  fs.writeFileSync(MANIFEST, '{\n' + keys.map(k => `  ${JSON.stringify(k)}: ${JSON.stringify(now[k])}`).join(',\n') + '\n}\n');
  console.log(`asset-versions.json: ${keys.length} assets pinned`);
  process.exit(0);
}

test('every asset loaded with ?v= has a new ?v= when its content changed', () => {
  const pinned = JSON.parse(fs.readFileSync(MANIFEST, 'utf8'));
  assert.deepEqual(problems(current(), pinned), [], 'run: node tests/asset-versions.test.cjs --update (after bumping ?v=)');
});

test('modules imported from C# are covered by the guard', () => {
  const found = dynamicImports();
  assert.ok(found.has('js/files-fast.js'), 'FileState imports files-fast.js with a ?v=');
  assert.ok(Object.keys(current()).includes('js/files-fast.js'));
});

test('the guard notices a changed asset that kept its ?v=', () => {
  const pinned = { 'js/ipop.js': ['20261214-b50', 'aaaa'] };
  assert.match(problems({ 'js/ipop.js': ['20261214-b50', 'bbbb'] }, pinned)[0], /did not/);
  assert.deepEqual(problems({ 'js/ipop.js': ['20261214-b50', 'aaaa'] }, pinned), []);
  assert.match(problems({ 'js/ipop.js': ['20261215-drop', 'bbbb'] }, pinned)[0], /out of date/);
});
