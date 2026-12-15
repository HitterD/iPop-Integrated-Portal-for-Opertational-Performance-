// Static assets that index.html loads with ?v= are served stale-while-revalidate by the service worker (sw.js):
// a returning browser keeps running the cached copy under the same URL, even after a deploy changed the file.
// BIGIS 66: PR #22 changed ipop.js but kept ?v=20261214-b50; the browser ran the OLD ipop.js with the NEW
// mail-attach.js ("ipop.mailSplitDrop is not a function"), and dropping a file silently did nothing.
//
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
  const html = fs.readFileSync(path.join(WWW, 'index.html'), 'utf8');
  const out = {};
  for (const m of html.matchAll(/(?:href|src)="((?!https?:|\/\/)[^"?]+)\?v=([^"]+)"/g)) {
    const file = path.join(WWW, m[1]);
    if (!fs.existsSync(file)) continue;
    let bytes = fs.readFileSync(file);
    if (TEXT.test(m[1])) bytes = Buffer.from(bytes.toString('utf8').replace(/\r\n/g, '\n'));
    out[m[1]] = [m[2], crypto.createHash('sha256').update(bytes).digest('hex').slice(0, 16)];
  }
  return out;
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

test('the guard notices a changed asset that kept its ?v=', () => {
  const pinned = { 'js/ipop.js': ['20261214-b50', 'aaaa'] };
  assert.match(problems({ 'js/ipop.js': ['20261214-b50', 'bbbb'] }, pinned)[0], /did not/);
  assert.deepEqual(problems({ 'js/ipop.js': ['20261214-b50', 'aaaa'] }, pinned), []);
  assert.match(problems({ 'js/ipop.js': ['20261215-drop', 'bbbb'] }, pinned)[0], /out of date/);
});
