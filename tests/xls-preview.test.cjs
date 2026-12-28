// B-1 (audit item 62): workbook data must reach the page as text, never as HTML.
// Runs the real self-hosted SheetJS against a minimal fake DOM that records every innerHTML write.
const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');
const fs = require('node:fs');

const web = path.join(__dirname, '..', 'src', 'IPop.Web', 'wwwroot');
const XLSX = require(path.join(web, 'lib', 'sheetjs', 'xlsx.full.min.js'));
const xp = require(path.join(web, 'js', 'xls-preview.js'));

const PAYLOAD = '<img src=x onerror=alert(1)>';
const htmlWrites = [];

class FakeElement {
  constructor(tag) {
    this.tagName = tag.toUpperCase();
    this.children = [];
    this.attributes = {};
    this.style = {};
    this.className = '';
    this.listeners = {};
    this._text = '';
    const self = this;
    this.classList = {
      toggle(name, on) { const set = new Set(self.className.split(' ').filter(Boolean)); on ? set.add(name) : set.delete(name); self.className = [...set].join(' '); },
      contains(name) { return self.className.split(' ').includes(name); },
    };
  }
  set innerHTML(v) { htmlWrites.push(String(v)); this.children = []; }
  get innerHTML() { return ''; }
  set textContent(v) { this._text = String(v); this.children = []; }
  get textContent() { return this._text + this.children.map(c => c.textContent).join(''); }
  setAttribute(k, v) { this.attributes[k] = String(v); }
  getAttribute(k) { return this.attributes[k] ?? null; }
  appendChild(c) { this.children.push(c); return c; }
  replaceChildren(...c) { this._text = ''; this.children = c; }
  addEventListener(type, fn) { (this.listeners[type] ??= []).push(fn); }
  click() { (this.listeners.click || []).forEach(f => f()); }
  all(tag) { const out = []; const walk = e => { if (e.tagName === tag) out.push(e); e.children.forEach(walk); }; walk(this); return out; }
}
const fakeDoc = hosts => ({
  createElement: tag => new FakeElement(tag),
  getElementById: id => hosts[id] ?? null,
});

function maliciousWorkbook() {
  const ws = XLSX.utils.aoa_to_sheet([
    ['Name', 'Value'],
    [PAYLOAD, '<script>alert(2)</script>'],
    ['click me', 'ok'],
    ['merged', null],
  ]);
  ws['A3'].l = { Target: 'javascript:alert(3)' };
  ws['B3'].l = { Target: 'https://example.com/report' };
  ws['!merges'] = [{ s: { r: 3, c: 0 }, e: { r: 3, c: 1 } }];
  const wb = XLSX.utils.book_new();
  XLSX.utils.book_append_sheet(wb, ws, PAYLOAD);
  XLSX.utils.book_append_sheet(wb, XLSX.utils.aoa_to_sheet([['second']]), 'Second');
  return wb;
}

test('self-hosted SheetJS is the patched release (CVE-2023-30533, CVE-2024-22363)', () => {
  const [maj, min, patch] = XLSX.version.split('.').map(Number);
  assert.ok(maj > 0 || min > 20 || (min === 20 && patch >= 2), `SheetJS ${XLSX.version} < 0.20.2`);
  const lazy = fs.readFileSync(path.join(web, 'js', 'lazy.js'), 'utf8');
  assert.doesNotMatch(lazy, /cdn\.jsdelivr\.net\/npm\/xlsx/);
  assert.match(lazy, /lib\/sheetjs\/xlsx\.full\.min\.js/);
});

for (const bookType of ['biff8', 'xlsx']) {
  test(`a ${bookType} sheet name and cells with HTML render as text`, () => {
    htmlWrites.length = 0;
    const bytes = XLSX.write(maliciousWorkbook(), { bookType, type: 'buffer' });
    const wb = XLSX.read(bytes, { type: 'buffer' });
    assert.equal(wb.SheetNames[0], PAYLOAD, 'Excel-style sheet name survives the round trip');

    const host = new FakeElement('div');
    xp.renderWorkbook(fakeDoc({}), XLSX, wb, host, 'attachment');

    const tabs = host.all('BUTTON');
    assert.equal(tabs.length, 2);
    assert.equal(tabs[0].textContent, PAYLOAD);
    assert.equal(host.all('IMG').length, 0);
    assert.equal(host.all('SCRIPT').length, 0);
    const cells = host.all('TD').map(td => td.textContent);
    assert.ok(cells.includes('<script>alert(2)</script>'));
    assert.deepEqual(htmlWrites, [], 'no innerHTML writes at all');

    tabs[1].click();
    assert.ok(tabs[1].classList.contains('on'));
    assert.deepEqual(host.all('TD').map(td => td.textContent), ['second']);
  });
}

test('only http(s) and mailto links become anchors', () => {
  const wb = maliciousWorkbook();
  const { table } = xp.buildTable(fakeDoc({}), XLSX, wb.Sheets[wb.SheetNames[0]]);
  const links = table.all('A').map(a => a.getAttribute('href'));
  assert.deepEqual(links, ['https://example.com/report']);
  assert.equal(xp.safeHref('javascript:alert(1)'), null);
  assert.equal(xp.safeHref(' JaVaScRiPt:alert(1)'), null);
  assert.equal(xp.safeHref('data:text/html,<b>'), null);
  assert.equal(xp.safeHref('mailto:ict@santos.co.id'), 'mailto:ict@santos.co.id');
});

test('merged cells get a span and covered cells are skipped', () => {
  const wb = maliciousWorkbook();
  const { table } = xp.buildTable(fakeDoc({}), XLSX, wb.Sheets[wb.SheetNames[0]]);
  const rows = table.all('TR');
  assert.equal(rows[3].children.length, 1);
  assert.equal(rows[3].children[0].getAttribute('colspan'), '2');
});

test('renderOffice (Files Quick Look) uses the same text-only path', () => {
  htmlWrites.length = 0;
  const host = new FakeElement('div');
  globalThis.document = fakeDoc({ 'office-preview': host });
  globalThis.XLSX = XLSX;
  try {
    const b64 = XLSX.write(maliciousWorkbook(), { bookType: 'biff8', type: 'base64' });
    assert.equal(xp.renderOffice(b64, 'xls'), true);
    assert.equal(host.all('BUTTON')[0].textContent, PAYLOAD);
    assert.equal(host.all('IMG').length, 0);
    assert.deepEqual(htmlWrites, []);
    assert.equal(xp.renderOffice(b64, 'docx'), false);
  } finally {
    delete globalThis.document;
    delete globalThis.XLSX;
  }
});

test('renderOffice fetches a signed URL itself (no base64 through WASM) and still draws text only', async () => {
  htmlWrites.length = 0;
  const host = new FakeElement('div');
  globalThis.document = fakeDoc({ 'office-preview': host });
  globalThis.XLSX = XLSX;
  const bytes = XLSX.write(maliciousWorkbook(), { bookType: 'biff8', type: 'buffer' });
  const asked = [];
  globalThis.fetch = async url => { asked.push(url); return { ok: true, arrayBuffer: async () => bytes.buffer.slice(bytes.byteOffset, bytes.byteOffset + bytes.byteLength) }; };
  try {
    assert.equal(await xp.renderOffice('https://ipop.example/api/files/get/T/a.xls', 'xls'), true);
    assert.deepEqual(asked, ['https://ipop.example/api/files/get/T/a.xls']);
    assert.equal(host.all('BUTTON')[0].textContent, PAYLOAD);
    assert.deepEqual(htmlWrites, []);
    // A refused or failed fetch shows the failure note, never a blank pane.
    globalThis.fetch = async () => ({ ok: false, status: 401 });
    const bad = new FakeElement('div');
    globalThis.document = fakeDoc({ 'office-preview': bad });
    assert.equal(await xp.renderOffice('https://ipop.example/x', 'xls'), true);
    assert.equal(bad.all('SPAN')[0].textContent, 'Preview failed - use Download.');
  } finally {
    delete globalThis.document;
    delete globalThis.XLSX;
    delete globalThis.fetch;
  }
});

test('ipop.js no longer builds sheet markup from workbook strings', () => {
  const src = fs.readFileSync(path.join(web, 'js', 'ipop.js'), 'utf8');
  assert.doesNotMatch(src, /sheet_to_html/);
  assert.doesNotMatch(src, /data-sheet="/);
  const index = fs.readFileSync(path.join(web, 'index.html'), 'utf8');
  assert.ok(index.indexOf('js/xls-preview.js') > index.indexOf('js/ipop.js'), 'xls-preview.js loads after ipop.js');
  assert.ok(index.indexOf('js/xls-preview.js') < index.indexOf('js/lazy.js'), 'and before lazy.js wraps it');
});
