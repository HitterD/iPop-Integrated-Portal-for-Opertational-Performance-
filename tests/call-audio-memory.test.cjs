// js/call-devices.js + js/call-audio-route.js (ui/calls-mobile): the Audio menu's data. A hand-picked mic / speaker lasts
// for one call; the native Android app's routes (earpiece, speaker,
// Bluetooth, headset) come from window.iPopAndroid when the app has them; iPhone says so instead of offering a speaker.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const www = p => fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot/js', p), 'utf8');
const plain = x => JSON.parse(JSON.stringify(x));
const sleep = ms => new Promise(r => setTimeout(r, ms));
const dev = (kind, deviceId, label, groupId = deviceId) => ({ kind, deviceId, label, groupId });

function harness({ devices, store = {}, sinkId = true, ua = 'Mozilla/5.0 (Linux; Android 14)', android = null, native = null } = {}) {
  const listeners = [];
  const mediaDevices = {
    list: devices,
    enumerateDevices: async () => mediaDevices.list.slice(),
    addEventListener: (type, fn) => { if (type === 'devicechange') listeners.push(fn); },
  };
  const data = { ...store };
  const localStorage = { getItem: k => (k in data ? data[k] : null), setItem: (k, v) => { data[k] = String(v); }, removeItem: k => { delete data[k]; } };
  const window = { ipopWakeLock: { set() {} }, localStorage };
  if (android) window.iPopAndroid = android;
  if (native) window.ipopNative = native;
  const ctx = {
    window, navigator: { mediaDevices, userAgent: ua, platform: 'iPhone', maxTouchPoints: 5 }, localStorage, console, setTimeout, clearTimeout,
    HTMLMediaElement: { prototype: sinkId ? { setSinkId() {} } : {} },
  };
  vm.runInNewContext(www('call-audio-route.js'), ctx);
  vm.runInNewContext(www('call-devices.js'), ctx);
  const told = [];
  window.ipopCallDevices.setNotifier({ invokeMethodAsync: async (m, msg, canUndo) => { told.push([m, msg, canUndo]); } });
  const pipe = () => { const p = { calls: [] }; p.input = async id => { p.calls.push(['input', id]); return true; }; p.output = async id => { p.calls.push(['output', id]); return true; }; return p; };
  const plug = async list => { mediaDevices.list = list; listeners.forEach(fn => fn()); await sleep(600); };
  return { api: window.ipopCallDevices, route: window.ipopAudioRoute, window, store: data, pipe, plug, told, key: 'ipop.call.audio.v1' };
}

const base = [
  dev('audioinput', 'default', 'Default - Mic A', 'g1'), dev('audioinput', 'mic-a', 'Mic A', 'g1'), dev('audioinput', 'usb', 'USB Headset'),
  dev('audiooutput', 'default', 'Default - Speakers A', 'g2'), dev('audiooutput', 'spk-a', 'Speakers A', 'g2'), dev('audiooutput', 'usb-out', 'USB Headset'),
];

// ── nothing is remembered: every call starts on the default (owner decision 2026-12-29) ─────

test('a mic or speaker picked by hand lasts for that call and is never stored', async () => {
  const h = harness({ devices: base });
  const p = h.pipe();
  h.api.attach(p);
  assert.equal(await h.api.setInput('usb'), true);
  assert.equal(await h.api.setOutput('usb-out'), true);
  assert.equal(h.store[h.key], undefined);
  h.api.detach(p, false);
  const q = h.pipe();
  h.api.attach(q);
  await sleep(50);
  assert.deepEqual(plain(h.api.selected()), { input: null, output: null });
  assert.deepEqual(q.calls, []);
});

test('a choice stored by an older version is dropped; the sound settings and the phone route next to it stay', async () => {
  const h = harness({ devices: base, store: { 'ipop.call.audio.v1': JSON.stringify({ input: 'usb', output: 'usb-out', route: 'speaker', sound: { ns: false } }) } });
  const p = h.pipe();
  h.api.attach(p);
  await sleep(50);
  assert.deepEqual(plain(h.api.selected()), { input: null, output: null });
  assert.deepEqual(p.calls, []);
  assert.deepEqual(JSON.parse(h.store[h.key]), { route: 'speaker', sound: { ns: false } });
});

test('the prep screen: a choice goes to the meeting that is joined, and is dropped when nobody joins', async () => {
  const h = harness({ devices: base });
  h.api.preview(true);
  await h.api.setInput('usb');
  const old = h.pipe();
  h.api.attach(old); h.api.detach(old, false);   // leaving the meeting before it must not drop the new choice
  assert.equal(h.api.selected().input, 'usb');
  const p = h.pipe();
  h.api.attach(p);
  h.api.preview(false);                           // the page goes away after joining
  assert.equal(h.api.selected().input, 'usb');
  h.api.detach(p, false);
  assert.equal(h.api.selected().input, null);

  h.api.preview(true);
  await h.api.setInput('usb');
  h.api.preview(false);
  assert.equal(h.api.selected().input, null);
});

test('the prep screen: a picked device that is pulled out is no longer the choice, and the lists are read again', async () => {
  const h = harness({ devices: base });
  h.api.preview(true);
  await h.api.setInput('usb');
  await h.plug(base.filter(d => d.deviceId !== 'usb'));
  assert.equal(h.api.selected().input, null);
  assert.deepEqual(plain(h.told.map(t => t[0])), ['OnDevicesChanged']);
});

test('private mode / no storage: the picker still works', async () => {
  const h = harness({ devices: base });
  h.window.localStorage.setItem = () => { throw new Error('denied'); };
  h.api.attach(h.pipe());
  assert.equal(await h.api.setInput('usb'), true);
});

// ── platform ──────────────────────────────────────────────────────────────────────

test('describe(): web, iPhone (no setSinkId) and native app', async () => {
  const web = await harness({ devices: base }).api.describe();
  assert.equal(web.platform, 'web');
  assert.equal(web.outputSupported, true);
  assert.equal(web.routes, null);

  const ios = await harness({ devices: base, sinkId: false, ua: 'Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X)' }).api.describe();
  assert.equal(ios.platform, 'ios');
  assert.equal(ios.outputSupported, false);

  // A desktop browser without setSinkId (Firefox) is not iPhone: no AirPlay hint, just "system default speaker".
  const firefox = await harness({ devices: base, sinkId: false, ua: 'Mozilla/5.0 (Windows NT 10.0; rv:130.0) Gecko/20100101 Firefox/130.0' }).api.describe();
  assert.equal(firefox.platform, 'web');
  assert.equal(firefox.outputSupported, false);
});

function androidApp(routes) {
  const state = { routes: routes.map(r => ({ ...r })), calls: [] };
  return {
    state,
    getAudioRoutes: () => JSON.stringify(state.routes),
    setAudioRoute: id => { state.calls.push(['set', id]); const r = state.routes.find(x => x.id === id || x.type === id); if (!r) return false; state.routes.forEach(x => (x.active = x === r)); return true; },
    resetAudioRoute: () => { state.calls.push(['reset']); },
  };
}
const phoneRoutes = [{ id: 'earpiece', type: 'earpiece', label: 'Earpiece', active: true }, { id: 'speaker', type: 'speaker', label: 'Speaker', active: false }];

test('native app: describe() lists the phone\'s routes; without the 2.1.0 methods nothing is offered', async () => {
  const app = androidApp(phoneRoutes);
  const d = await harness({ devices: base, android: app }).api.describe();
  assert.equal(d.platform, 'native');
  assert.deepEqual(plain(d.routes.map(r => [r.id, r.type, r.active])), [['earpiece', 'earpiece', true], ['speaker', 'speaker', false]]);

  const old = await harness({ devices: base, android: { getAppVersion: () => '2.0.1' } }).api.describe();   // an older app: no getAudioRoutes
  assert.equal(old.platform, 'web');
  assert.equal(old.routes, null);
});

test('native app: picking a route moves the call, is remembered, and is handed back when the call ends', async () => {
  const app = androidApp(phoneRoutes);
  const h = harness({ devices: base, android: app });
  const p = h.pipe();
  h.api.attach(p);
  assert.equal(await h.api.setRoute('speaker'), true);
  assert.deepEqual(plain(app.state.calls), [['set', 'speaker']]);
  assert.equal(JSON.parse(h.store[h.key]).route, 'speaker');
  assert.equal(await h.api.setRoute('nothing'), false);
  h.api.detach(p, false);
  assert.deepEqual(plain(app.state.calls.at(-1)), ['reset']);
});

test('native app: the remembered route is applied after the app\'s own call-start routing, but never over a headset', async () => {
  const app = androidApp(phoneRoutes);
  const h = harness({ devices: base, android: app, store: { 'ipop.call.audio.v1': JSON.stringify({ route: 'speaker' }) } });
  h.api.attach(h.pipe());
  await sleep(1000);
  assert.deepEqual(plain(app.state.calls), [['set', 'speaker']]);

  const withBt = androidApp([{ id: 'earpiece', type: 'earpiece', label: 'Earpiece', active: false }, { id: 'speaker', type: 'speaker', label: 'Speaker', active: false }, { id: 'bluetooth:1', type: 'bluetooth', label: 'Buds', active: true }]);
  const h2 = harness({ devices: base, android: withBt, store: { 'ipop.call.audio.v1': JSON.stringify({ route: 'speaker' }) } });
  h2.api.attach(h2.pipe());
  await sleep(1000);
  assert.deepEqual(plain(withBt.state.calls), [], 'the phone already moved to the headset: keep it');
});

test('native app: plugging a headset in says "Switched to …" with Undo; Undo puts the old route back', async () => {
  const app = androidApp(phoneRoutes);
  const native = {};
  const h = harness({ devices: base, android: app, native });
  h.api.attach(h.pipe());
  await sleep(30);
  h.route.onChange(() => { });   // first subscription installs the wrapper on window.ipopNative
  const bt = [{ id: 'earpiece', type: 'earpiece', label: 'Earpiece', active: false }, phoneRoutes[1], { id: 'bluetooth:1', type: 'bluetooth', label: 'Galaxy Buds2 Pro', active: true }];
  native.onAudioRoutesChanged(JSON.stringify(bt));
  assert.deepEqual(plain(h.told.filter(t => t[0] === 'OnDeviceSwitched')), [['OnDeviceSwitched', 'Switched to Galaxy Buds2 Pro', true]]);
  assert.ok(h.told.some(t => t[0] === 'OnDevicesChanged'), 'an open Audio menu re-reads');
  app.state.routes = bt.map(r => ({ ...r }));
  assert.equal(await h.api.undo(), true);
  assert.deepEqual(plain(app.state.calls.at(-1)), ['set', 'earpiece']);
});

test('native app: the active headset pulled out says "Switched to …" without Undo', async () => {
  const app = androidApp([...phoneRoutes.map(r => ({ ...r, active: false })), { id: 'bluetooth:1', type: 'bluetooth', label: 'Buds', active: true }]);
  const native = {};
  const h = harness({ devices: base, android: app, native });
  h.api.attach(h.pipe());
  h.route.onChange(() => { });
  native.onAudioRoutesChanged(JSON.stringify([{ id: 'earpiece', type: 'earpiece', label: 'Earpiece', active: true }, phoneRoutes[1]]));
  assert.deepEqual(plain(h.told.filter(t => t[0] === 'OnDeviceSwitched')), [['OnDeviceSwitched', 'Switched to Earpiece', false]]);
});

test('native app: a route the user picked does not produce a "Switched to" toast', async () => {
  const app = androidApp(phoneRoutes);
  const native = {};
  const h = harness({ devices: base, android: app, native });
  h.api.attach(h.pipe());
  h.route.onChange(() => { });
  native.onAudioRoutesChanged(JSON.stringify([{ id: 'earpiece', type: 'earpiece', label: 'Earpiece', active: false }, { ...phoneRoutes[1], active: true }]));
  assert.deepEqual(h.told.filter(t => t[0] === 'OnDeviceSwitched'), []);
});

test('call-audio-route.js: feature-detected and tolerant of bad data', () => {
  const none = harness({ devices: base });
  assert.equal(none.route.supported(), false);
  assert.equal(none.route.list(), null);
  assert.equal(none.route.set('speaker'), false);

  const bad = harness({ devices: base, android: { getAudioRoutes: () => 'not json', setAudioRoute: () => { throw new Error('x'); } } });
  assert.equal(bad.route.supported(), true);
  assert.equal(bad.route.list(), null);
  assert.equal(bad.route.set('speaker'), false);

  const prev = [];
  const native = { onAudioRoutesChanged: r => prev.push(r) };
  const h = harness({ devices: base, android: androidApp(phoneRoutes), native });
  const got = [];
  h.route.onChange(r => got.push(r));
  native.onAudioRoutesChanged('[{"id":"speaker","type":"speaker","label":"Speaker","active":true}]');
  assert.equal(prev.length, 1, 'an existing onAudioRoutesChanged keeps working');
  assert.deepEqual(plain(got[0]), [{ id: 'speaker', type: 'speaker', label: 'Speaker', active: true }]);

  const fanned = [];
  const n2 = { onAudioRoutes: fn => fanned.push(fn) };
  const h2 = harness({ devices: base, android: androidApp(phoneRoutes), native: n2 });
  h2.route.onChange(() => { });
  assert.equal(fanned.length, 1, 'native-app.js\'s own fan-out is used when it exists');
});

test('native app: one name per route in the menu and the toast ("Speaker", "Earpiece"), whatever the phone calls them', async () => {
  const app = androidApp([{ id: 'earpiece', type: 'earpiece', label: 'Phone earpiece', active: false }, { id: 'speaker', type: 'speaker', label: 'Phone loudspeaker', active: false }, { id: 'bluetooth:1', type: 'bluetooth', label: 'Buds', active: true }]);
  const native = {};
  const h = harness({ devices: base, android: app, native });
  h.api.attach(h.pipe());
  h.route.onChange(() => { });
  native.onAudioRoutesChanged(JSON.stringify([{ id: 'earpiece', type: 'earpiece', label: 'Phone earpiece', active: false }, { id: 'speaker', type: 'speaker', label: 'Phone loudspeaker', active: true }]));
  assert.deepEqual(plain(h.told.filter(t => t[0] === 'OnDeviceSwitched')), [['OnDeviceSwitched', 'Switched to Speaker', false]]);
});
