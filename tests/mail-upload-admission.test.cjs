const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');
const source = fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot/js/ipop.js'), 'utf8');
function setup(fetch, send) {
  const events = [];
  const window = { addEventListener() {}, isSecureContext: false };
  const sandbox = { window, navigator: {}, document: { documentElement: { setAttribute() {} } },
    localStorage: { getItem() { return null; } }, matchMedia: () => ({ matches: false }),
    URL, AbortController, performance, Date, Math, setTimeout, clearTimeout, fetch,
    FormData: class { append() {} }, XMLHttpRequest: class {
      constructor() { this.upload = {}; this.headers = {}; }
      open(method, url) { this.url = url; }
      setRequestHeader(k, v) { this.headers[k] = v; }
      send(body) { events.push(this); send(this, body); }
    } };
  Object.defineProperty(sandbox, 'ipop', { get: () => window.ipop });
  vm.runInNewContext(source, sandbox);
  const bridge = { invokeMethodAsync: async (method, refresh) => method === 'Token' ? (refresh ? 'new-token' : 'token') : undefined };
  const input = { tagName: 'INPUT', files: [{ name: 'one.txt', size: 10 }], value: 'selected' };
  return { helpers: window.ipop, events, bridge, input };
}
const response = (status, body = {}, retry = null) => ({ status, ok: status >= 200 && status < 300,
  headers: { get: () => retry }, json: async () => body });

test('Mail sends no multipart before reservation resolves and never retries uncertain transport', async () => {
  let grant;
  const calls = [];
  const s = setup(async (url, options) => {
    calls.push(options);
    if (options.method === 'DELETE') return response(204);
    return new Promise(resolve => { grant = () => resolve(response(200, { token: 'permit' })); });
  }, xhr => xhr.onerror());
  const pending = s.helpers.mailUploadInput(s.input, 'https://api.example/api/mail/attachments/upload', s.bridge, 5, 100);
  await new Promise(resolve => setImmediate(resolve));
  assert.equal(s.events.length, 0);
  assert.equal(calls[0].body, undefined);
  grant();
  const result = await pending;
  assert.equal(s.events.length, 1);
  assert.equal(s.events[0].headers['X-Upload-Reservation'], 'permit');
  assert.equal(result.files.length, 0);
  assert.equal(result.errors.length, 1);
  assert.equal(calls.filter(c => c.method === 'POST').length, 1);
  assert.equal(calls.filter(c => c.method === 'DELETE').length, 1);
});

test('reservation retries respect Retry-After, bounded deadline, and auth refresh before body', async () => {
  const calls = []; const waits = [];
  const s = setup(async (_, options) => {
    calls.push(options);
    if (options.method === 'DELETE') return response(204);
    const attempt = calls.filter(c => c.method === 'POST').length;
    return attempt === 1 ? response(401) : attempt === 2 ? response(429, {}, '5') : response(200, { token: 'permit' });
  }, xhr => { xhr.status = 200; xhr.responseText = '[{"id":"saved"}]'; xhr.onload(); });
  const lease = await s.helpers.reserveUpload('https://api.example/api/mail/attachments/upload', s.bridge,
    { sleep: async ms => waits.push(ms), random: () => 0 });
  assert.ok(waits[0] >= 5000);
  assert.equal(lease.token, 'new-token');
  await lease.cancel();
  assert.equal(s.events.length, 0);
  const short = setup(async () => response(429, {}, '120'), () => assert.fail('No upload on busy'));
  await assert.rejects(() => short.helpers.reserveUpload('https://api.example/api/mail/attachments/upload', short.bridge,
    { deadlineMs: 100, sleep: async () => assert.fail('Must not wait past deadline') }));
});

test('lost reservation responses have bounded retries and never send multipart', async () => {
  let calls = 0, time = 0;
  const s = setup(async () => { calls++; throw new Error('offline'); }, () => assert.fail('No multipart without permit'));
  await assert.rejects(() => s.helpers.reserveUpload('https://api.example/api/mail/attachments/upload', s.bridge,
    { now: () => time, sleep: async ms => { time += ms; }, random: () => 0 }));
  assert.equal(calls, 10);
  assert.equal(s.events.length, 0);
  assert.ok(time < 60000);
});

test('Mail does not retry multipart even for HTTP errors; reservations are cancelled on setup failure', async () => {
  for (const status of [401, 409, 429, 500]) {
    let cancelled = 0;
    const s = setup(async (_, o) => { if (o.method === 'DELETE') { cancelled++; return response(204); }
      return response(200, { token: 'permit' }); }, xhr => { xhr.status = status; xhr.onload(); });
    const result = await s.helpers.mailUploadInput(s.input, 'https://api.example/api/mail/attachments/upload', s.bridge, 5, 100);
    assert.equal(s.events.length, 1); assert.equal(result.errors.length, 1); assert.equal(cancelled, 1);
  }
  let cancelled = 0;
  const s = setup(async (_, o) => { if (o.method === 'DELETE') cancelled++; return response(200, { token: 'permit' }); },
    () => { throw new Error('setup failed'); });
  const result = await s.helpers.mailUploadInput(s.input, 'https://api.example/api/mail/attachments/upload', s.bridge, 5, 100);
  assert.equal(result.errors.length, 1); assert.equal(cancelled, 1);
});

test('every offered file gets a row: refused ones (empty, too big, over the file limit, dropped folders) say why and the rest upload', async () => {
  const said = [];
  const s = setup(async (_, o) => o.method === 'DELETE' ? response(204) : response(200, { token: 'permit' }),
    xhr => { xhr.status = 200; xhr.responseText = '[{"id":"saved"}]'; xhr.onload(); });
  s.bridge.invokeMethodAsync = async (method, ...args) => { said.push([method, ...args]); return method === 'Token' ? 'token' : undefined; };
  s.helpers._mailRejected = [{ name: 'Desain UI Mail', size: 0, error: "Folders can't be attached." }];
  const files = [{ name: 'ok1.pdf', size: 10 }, { name: 'empty.pdf', size: 0 }, { name: 'huge.mp4', size: 500 }, { name: 'ok2.pdf', size: 10 }, { name: 'late.pdf', size: 10 }];
  s.input.files = files;
  // limit 2: ok1 and ok2 go; late.pdf is over the limit, not silently dropped
  const result = await s.helpers.mailUploadInput(s.input, 'https://api.example/api/mail/attachments/upload', s.bridge, 2, 100);
  const queue = said.find(c => c[0] === 'Queue')[1];
  assert.deepEqual(queue.map(r => [r.name, !!r.error]), [['Desain UI Mail', true], ['ok1.pdf', false], ['empty.pdf', true], ['huge.mp4', true], ['ok2.pdf', false], ['late.pdf', true]]);
  assert.match(queue[3].error, /Over 0 MB|Over \d+ MB/);
  assert.match(queue[5].error, /2-file limit/);
  assert.equal(result.files.length, 2);
  assert.equal(said.filter(c => c[0] === 'FileDone').length, 2);
  assert.deepEqual(said.filter(c => c[0] === 'FileDone').map(c => c[1]), [1, 4]);
  assert.equal(result.errors.length, 4);
  assert.equal(s.helpers._mailRejected.length, 0);
});

test('a drop is split by the browser directory entry, not by size: a tiny extensionless file stays a file', () => {
  const s = setup(async () => response(200), () => {});
  const file = (name, size = 10, type = '') => ({ name, size, type });
  const item = (f, dir) => ({ kind: 'file', webkitGetAsEntry: () => ({ isDirectory: !!dir, name: f.name }), getAsFile: () => f });
  const dt = { items: [item(file('LICENSE')), item(file('Makefile', 0)), item(file('Desain UI Mail', 0), true), item(file('a.pdf', 5000, 'application/pdf'))], files: [] };
  const r = s.helpers.mailSplitDrop(dt);
  assert.equal(JSON.stringify(r.files.map(f => f.name)), '["LICENSE","Makefile","a.pdf"]');
  assert.equal(JSON.stringify(r.folders), '["Desain UI Mail"]');
  // no entry API: everything is a file
  const plain = s.helpers.mailSplitDrop({ items: [{ kind: 'file' }], files: [file('x.txt')] });
  assert.equal(JSON.stringify(plain.files.map(f => f.name)), '["x.txt"]');
  assert.equal(plain.folders.length, 0);
});
