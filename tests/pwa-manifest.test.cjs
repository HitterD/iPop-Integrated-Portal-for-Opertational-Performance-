// node --test tests/pwa-manifest.test.cjs — installable PWA (Wave 1, mockup v1 frames q, r, r2).
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const WEB = path.join(__dirname, '..', 'src', 'IPop.Web', 'wwwroot');
const manifest = JSON.parse(fs.readFileSync(path.join(WEB, 'manifest.webmanifest'), 'utf8'));

function pngSize(file) {
  const b = fs.readFileSync(file);
  assert.equal(b.toString('latin1', 1, 4), 'PNG', file + ' is a PNG');
  assert.equal(b.toString('latin1', 12, 16), 'IHDR');
  return [b.readUInt32BE(16), b.readUInt32BE(20)];
}

test('identity, scope and colours', () => {
  assert.equal(manifest.id, '/');
  assert.equal(manifest.name, 'iPop');
  assert.equal(manifest.short_name, 'iPop');
  assert.equal(manifest.start_url, '/dashboard?source=pwa');
  assert.equal(manifest.scope, '/');
  assert.equal(manifest.display, 'standalone');
  assert.equal(manifest.theme_color, '#123528');
  assert.equal(manifest.background_color, '#123528');
});

test('any + maskable icons at 192 and 512, each file has the stated size', () => {
  for (const purpose of ['any', 'maskable'])
    for (const size of [192, 512]) {
      const icon = manifest.icons.find(i => i.purpose === purpose && i.sizes === `${size}x${size}`);
      assert.ok(icon, `${purpose} ${size}`);
      assert.equal(icon.type, 'image/png');
      assert.deepEqual(pngSize(path.join(WEB, icon.src)), [size, size], icon.src);
    }
});

test('shortcuts for Chat, Mail and Calendar', () => {
  assert.deepEqual(manifest.shortcuts.map(s => [s.name, s.url]), [['Chat', '/chat'], ['Mail', '/mail'], ['Calendar', '/calendar']]);
  for (const s of manifest.shortcuts) for (const i of s.icons) assert.ok(fs.existsSync(path.join(WEB, i.src)), i.src);
});

test('iOS startup images exist at the sizes index.html links, and each media query matches its file', () => {
  const html = fs.readFileSync(path.join(WEB, 'index.html'), 'utf8');
  const links = [...html.matchAll(/rel="apple-touch-startup-image" href="([^"]+)" media="([^"]+)"/g)].map(m => [m[1], m[2]]);
  assert.ok(links.length >= 10, 'one startup image per iPhone size');
  for (const [l, media] of links) {
    const [w, h] = l.match(/(\d+)x(\d+)/).slice(1).map(Number);
    assert.deepEqual(pngSize(path.join(WEB, l)), [w, h], l);
    const [cw, ch, dpr] = [/device-width: (\d+)px/, /device-height: (\d+)px/, /pixel-ratio: (\d+)/].map(r => Number(media.match(r)[1]));
    assert.deepEqual([cw * dpr, ch * dpr], [w, h], `${l}: media query is ${cw}x${ch}@${dpr}`);
  }
});

test('BIGIS 105: iPhone 16/17 Pro (402x874) and Pro Max (440x956) have a startup image', () => {
  const html = fs.readFileSync(path.join(WEB, 'index.html'), 'utf8');
  for (const [w, h] of [[402, 874], [440, 956], [393, 852]])
    assert.match(html, new RegExp(`device-width: ${w}px\\) and \\(device-height: ${h}px\\)`), `${w}x${h}`);
});

test('desktop keeps its grey theme colour; phones get forest green', () => {
  const html = fs.readFileSync(path.join(WEB, 'index.html'), 'utf8');
  assert.match(html, /<meta name="theme-color" content="#F5F5F7" \/>/);
  assert.match(html, /<meta name="theme-color" content="#123528" media="\(max-width: 767px\)" \/>/);
});
