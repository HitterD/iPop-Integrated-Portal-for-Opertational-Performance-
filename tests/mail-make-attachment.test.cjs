// Item 947: "Make attachment" on a pasted picture. The picture stays in the email until its file is really attached:
// a refused or failed upload must not take it away. Runs the real ipop.js and mail-attach.js with a fake browser.
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');
const read = f => fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot/js', f), 'utf8');
const URL_ = 'https://api.example/api/mail/attachments/upload';
const tick = () => new Promise(resolve => setImmediate(resolve));

/** `onChange` is what the page does when a file is handed to its input. */
function setup(onChange) {
  const s = { sent: [], changed: 0, img: { isConnected: true, remove() { this.isConnected = false; }, getBoundingClientRect: () => ({ right: 0, top: 0 }) } };
  const input = { tagName: 'INPUT', files: [], value: '', dispatchEvent: () => { s.done = onChange(s); } };
  const pill = { style: {}, setAttribute() {}, addEventListener: (_, f) => { pill.click = f; }, remove() {}, contains: () => false };
  const document = { documentElement: { setAttribute() {} }, body: { appendChild() {} }, createElement: () => pill, addEventListener() {}, removeEventListener() {},
    querySelector: q => q.includes('mc-file-input') ? input : null, querySelectorAll: () => [] };
  const window = { addEventListener() {}, isSecureContext: false };
  const sandbox = { window, document, navigator: {}, console: { warn() {} }, localStorage: { getItem: () => null }, matchMedia: () => ({ matches: false }),
    URL, AbortController, performance, Date, Math, setTimeout: () => 0, clearTimeout() {}, setInterval: () => 0, clearInterval() {}, innerWidth: 900, innerHeight: 700, Event,
    File: class { constructor(parts, name, o) { this.name = name; this.size = parts[0].size; this.type = o.type; } },
    DataTransfer: class { constructor() { this.files = []; this.items = { add: f => this.files.push(f) }; } },
    FormData: class { append() {} },
    fetch: async () => ({ ok: true, status: 200, headers: { get: () => null }, json: async () => ({ token: 'permit' }) }),
    XMLHttpRequest: class { constructor() { this.upload = {}; } open() {} setRequestHeader() {} send() { s.sent.push(this); } abort() { this.onabort(); } } };
  for (const k of ['ipop', 'ipopMailAttach']) Object.defineProperty(sandbox, k, { get: () => window[k] });
  vm.runInNewContext(read('ipop.js'), sandbox);
  vm.runInNewContext(read('mail-attach.js'), sandbox);
  const bridge = { invokeMethodAsync: async m => m === 'Token' ? 'token' : undefined };
  s.ipop = window.ipop;
  s.input = input;
  s.upload = () => s.ipop.mailUploadInput(input, URL_, bridge, 20, 1000, 'm1');
  s.answer = async (status, body) => { while (!s.sent.length) await tick(); const x = s.sent.shift(); x.status = status; x.responseText = JSON.stringify(body); x.onload(); };
  s.makeAttachment = () => {
    window.ipopMailAttach.pasteChoice(s.img, { name: 'image.png', type: 'image/png', size: 10 }, () => s.changed++);
    pill.click({ target: { closest: () => ({ dataset: { act: 'attach' } }) } });
  };
  return s;
}

test('the picture leaves the email once its file is attached, and not before', async () => {
  const s = setup(x => x.upload());
  s.makeAttachment();
  while (!s.sent.length) await tick();
  assert.equal(s.img.isConnected, true, 'still there while the file is on its way');
  await s.answer(200, [{ id: 'a1' }]);
  const r = await s.done;
  assert.equal(r.files.length, 1);
  assert.equal(s.img.isConnected, false);
  assert.equal(s.changed, 1);
});

test('refused by the page (another upload is running, or the email is being sent): the picture stays', async () => {
  const s = setup(x => x.ipop.clearFileInput('.outlook-composer .mc-file-input'));
  s.makeAttachment();
  assert.equal(s.img.isConnected, true);
  // the next upload is about another file: it must not take the picture either
  s.input.files = [{ name: 'report.pdf', size: 5 }];
  const next = s.upload();
  await s.answer(200, [{ id: 'a2' }]);
  await next;
  assert.equal(s.img.isConnected, true);
  assert.equal(s.changed, 0);
});

test('an upload that already ran does not take the picture when it ends', async () => {
  const s = setup(x => x.ipop.clearFileInput('.outlook-composer .mc-file-input'));
  s.input.files = [{ name: 'big.zip', size: 500 }];
  const running = s.upload();
  while (!s.sent.length) await tick();
  s.makeAttachment();
  await s.answer(200, [{ id: 'a3' }]);
  await running;
  assert.equal(s.img.isConnected, true);
});

for (const [what, status, body] of [['server error', 500, null], ['too large', 413, null], ['connection dropped', 0, null], ['an answer without a file', 200, []]])
  test(`failed upload (${what}): the picture stays`, async () => {
    const s = setup(x => x.upload());
    s.makeAttachment();
    await s.answer(status, body);
    await s.done;
    assert.equal(s.img.isConnected, true);
    assert.equal(s.changed, 0);
  });

test('a file the upload itself refuses (too big): the picture stays', async () => {
  const s = setup(x => x.ipop.mailUploadInput(x.input, URL_, { invokeMethodAsync: async () => undefined }, 20, 5, 'm1'));
  s.makeAttachment();
  assert.equal((await s.done).errors.length, 1);
  assert.equal(s.img.isConnected, true);
});

test('the email is closed while the file is on its way: nothing is touched', async () => {
  const s = setup(x => x.upload());
  s.makeAttachment();
  while (!s.sent.length) await tick();
  s.ipop.mailCancelUpload('m1');
  await s.done;
  assert.equal(s.img.isConnected, true);
  assert.equal(s.changed, 0);
});
