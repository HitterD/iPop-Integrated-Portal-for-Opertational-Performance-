// Item 937: an upload ends with the message it was started in. Runs the real ipop.js with a fake browser.
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');
const source = fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot/js/ipop.js'), 'utf8');
const URL_ = 'https://api.example/api/mail/attachments/upload';
const tick = () => new Promise(resolve => setImmediate(resolve));

function setup(reserve) {
  const s = { sent: [], released: 0, reserved: 0, said: [] };
  const window = { addEventListener() {}, isSecureContext: false };
  const sandbox = { window, navigator: {}, document: { documentElement: { setAttribute() {} } }, console: { warn() {} },
    localStorage: { getItem() { return null; } }, matchMedia: () => ({ matches: false }),
    URL, AbortController, performance, Date, Math, setTimeout, clearTimeout, FormData: class { append() {} },
    fetch: async (_, o) => {
      if (o.method === 'DELETE') { s.released++; return { ok: true, status: 204, headers: { get: () => null } }; }
      s.reserved++;
      if (reserve) await reserve();
      return { ok: true, status: 200, headers: { get: () => null }, json: async () => ({ token: 'permit' }) };
    },
    XMLHttpRequest: class {
      constructor() { this.upload = {}; }
      open() {} setRequestHeader() {}
      send() { s.sent.push(this); }
      abort() { this.aborted = true; this.onabort(); }
    } };
  Object.defineProperty(sandbox, 'ipop', { get: () => window.ipop });
  vm.runInNewContext(source, sandbox);
  s.ipop = window.ipop;
  s.bridge = { invokeMethodAsync: async (m, ...a) => { s.said.push([m, ...a]); return m === 'Token' ? 'token' : undefined; } };
  s.input = (...names) => ({ tagName: 'INPUT', files: names.map(name => ({ name, size: 10 })), value: 'picked' });
  return s;
}

test('cancel stops the file on its way and never starts the next one', async () => {
  const s = setup(), input = s.input('one', 'two');
  const pending = s.ipop.mailUploadInput(input, URL_, s.bridge, 5, 100, 'm1');
  while (!s.sent.length) await tick();
  s.ipop.mailCancelUpload('m1');
  assert.equal(input.value, '', 'the same file can be picked again in the next message');
  input.value = 'picked for the next message';
  const r = await pending;
  assert.equal(s.sent.length, 1);
  assert.equal(s.sent[0].aborted, true);
  assert.equal(r.files.length, 0);
  assert.equal(s.released, s.reserved, 'every upload slot is given back');
  assert.equal(input.value, 'picked for the next message', 'the ended upload leaves the next message\'s pick alone');
});

test('cancel while waiting for a slot sends nothing and gives the slot back', async () => {
  let grant;
  const s = setup(() => new Promise(resolve => { grant = resolve; }));
  const pending = s.ipop.mailUploadInput(s.input('one'), URL_, s.bridge, 5, 100, 'm1');
  while (!grant) await tick();
  s.ipop.mailCancelUpload('m1');
  grant();
  await pending;
  assert.equal(s.sent.length, 0);
  assert.equal(s.released, 1);
});

test('cancel touches only its own upload', async () => {
  const s = setup();
  const a = s.ipop.mailUploadInput(s.input('a'), URL_, s.bridge, 5, 100, 'a');
  const b = s.ipop.mailUploadInput(s.input('b'), URL_, s.bridge, 5, 100, 'b');
  while (s.sent.length < 2) await tick();
  s.ipop.mailCancelUpload('a');
  s.ipop.mailCancelUpload('unknown');
  assert.equal(s.sent.filter(x => x.aborted).length, 1);
  const xhr = s.sent.find(x => !x.aborted);
  xhr.status = 200; xhr.responseText = '[{"id":"saved"}]'; xhr.onload();
  assert.equal((await b).files.length, 1);
  assert.equal((await a).files.length, 0);
  assert.equal(s.ipop._mailUploads.size, 0);
});
