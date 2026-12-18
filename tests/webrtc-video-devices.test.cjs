// js/webrtc-video-devices.js: Meeting settings camera list for 1:1 calls and "video calls play on the loudspeaker" in the
// native Android app (earpiece -> speaker only; a headset or Bluetooth the person uses stays).
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const file = path.join(__dirname, '../src/IPop.Web/wwwroot/js/webrtc-video-devices.js');
const pure = require(file);
const plain = x => JSON.parse(JSON.stringify(x));

test('facing: browser facingMode first, then the label, else unknown', () => {
  assert.equal(pure.facingOf({ facingMode: 'environment', label: 'front' }), 'environment');
  assert.equal(pure.facingOf({ label: 'camera2 1, facing front' }), 'user');
  assert.equal(pure.facingOf({ label: 'Back Camera' }), 'environment');
  assert.equal(pure.facingOf({ label: 'Integrated Webcam' }), '');
});

const routes = (active, ...extra) => [
  { id: 'earpiece', type: 'earpiece', active: active === 'earpiece' },
  { id: 'speaker', type: 'speaker', active: active === 'speaker' },
  ...extra,
];

test('camera on: earpiece moves to the loudspeaker', () => {
  assert.equal(pure.speakerRoute(routes('earpiece')), 'speaker');
});

test('camera on: Bluetooth or a wired headset in use stays; already on speaker = nothing to do', () => {
  assert.equal(pure.speakerRoute(routes(null, { id: 'bluetooth:7', type: 'bluetooth', active: true })), null);
  assert.equal(pure.speakerRoute(routes(null, { id: 'headset:3', type: 'headset', active: true })), null);
  assert.equal(pure.speakerRoute(routes('speaker')), null);
  assert.equal(pure.speakerRoute(null), null);
  assert.equal(pure.speakerRoute([{ id: 'earpiece', type: 'earpiece', active: true }]), null);   // no loudspeaker listed
});

function browser({ bridge, devices = [], track = null, picked = false }) {
  const set = [];
  const window = {
    ipopCallDevices: { routePicked: () => picked },
    ipopAudioRoute: bridge === undefined ? undefined : {
      supported: () => !!bridge, list: () => bridge, set: id => { set.push(id); return true; },
    },
    ipopCallVideo: { localTrack: () => track, chosenCamera: () => null },
  };
  const els = {};
  const document = { getElementById: id => els[id] || null };
  vm.runInNewContext(fs.readFileSync(file, 'utf8'), {
    window, document, console,
    navigator: { mediaDevices: { enumerateDevices: async () => devices } },
    MediaStream: class { constructor(t) { this.t = t; } getVideoTracks() { return this.t; } },
  });
  return { api: window.ipopCallVideoDevices, set, els };
}

test('speakerForVideo goes through the native bridge only, and never in a browser', () => {
  const phone = browser({ bridge: routes('earpiece') });
  assert.equal(phone.api.speakerForVideo(), true);
  assert.deepEqual(phone.set, ['speaker']);
  const web = browser({ bridge: undefined });
  assert.equal(web.api.speakerForVideo(), false);
});

test('camera list: one row per camera, the one in use ticked', async () => {
  const cam = (deviceId, label) => ({ kind: 'videoinput', deviceId, label });
  const track = { getSettings: () => ({ deviceId: 'b' }) };
  const b = browser({ devices: [cam('a', 'Front camera'), cam('b', 'Back camera'), cam('b', 'Back camera'), { kind: 'audioinput', deviceId: 'm' }], track });
  assert.deepEqual(plain(await b.api.list()), [
    { id: 'a', label: 'Front camera', facing: 'user', on: false },
    { id: 'b', label: 'Back camera', facing: 'environment', on: true },
  ]);
});

test('preview shows the live camera track, muted; no camera = empty', () => {
  const track = { id: 't' };
  const b = browser({ track });
  b.els.p = { srcObject: null, play: () => Promise.resolve() };
  assert.equal(b.api.preview('p'), true);
  assert.equal(b.els.p.muted, true);
  assert.equal(b.els.p.srcObject.t[0], track);
  assert.equal(b.api.preview('missing'), false);
});

test('speakerForVideo moves at most once per call, and never over a route picked by hand', () => {
  const phone = browser({ bridge: routes('earpiece') });
  assert.equal(phone.api.speakerForVideo('call-1'), true);
  assert.equal(phone.api.speakerForVideo('call-1'), false, 'camera off and on again in the same call: no second move');
  assert.equal(phone.api.speakerForVideo('call-2'), true, 'a new call may move again');
  assert.deepEqual(phone.set, ['speaker', 'speaker']);
  const picked = browser({ bridge: routes('earpiece'), picked: true });
  assert.equal(picked.api.speakerForVideo('call-1'), false);
  assert.deepEqual(picked.set, []);
});
