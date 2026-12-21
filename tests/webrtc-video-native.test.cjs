// js/webrtc-video.js switch: on by default once /api/calls/config says videoEnabled (the server kill switch), off before
// that config, off when the server says false, off with the localStorage opt-out '0', and in the Android app only from
// 2.2.0 (iPopAndroid.supportsVideo). The app hears when the camera turns on / off (its ongoing-call service gets / drops
// the camera type), and a refused camera points at Android Settings.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const file = path.join(__dirname, '../src/IPop.Web/wwwroot/js/webrtc-video.js');
const pure = require(file);

test('native video: only an app that says supportsVideo() === true', () => {
  assert.equal(pure.nativeVideo({ supportsVideo: () => true }), true);
  assert.equal(pure.nativeVideo({ supportsVideo: () => false }), false, 'not on an iPop page (the bridge refuses)');
  assert.equal(pure.nativeVideo({ getAppVersion: () => '2.1.1' }), false, '2.1.1 has no supportsVideo');
  assert.equal(pure.nativeVideo({ supportsVideo: () => { throw new Error('x'); } }), false);
  assert.equal(pure.nativeVideo(undefined), false);
});

test('a refused camera: Android Settings in the app, the site setting in a browser', () => {
  assert.match(pure.cameraError({ name: 'NotAllowedError' }, true).message, /Android Settings > Apps > iPop > Permissions > Camera/);
  assert.match(pure.cameraError({ name: 'NotAllowedError' }, false).message, /for this site/);
});

function app(bridge, stored, server = true) {
  const window = { iPopAndroid: bridge, localStorage: { getItem: k => (k === 'ipop.call.video' ? stored : null) } };
  let camTrack = null;
  const navigator = { mediaDevices: { getUserMedia: async () => { camTrack = { kind: 'video', id: 'c', stop() { }, contentHint: '', addEventListener() { }, getSettings: () => ({}) }; return { getVideoTracks: () => [camTrack] }; }, enumerateDevices: async () => [] } };
  vm.runInNewContext(fs.readFileSync(file, 'utf8'), { window, navigator, document: { querySelectorAll: () => [] }, console, MediaStream: class { constructor(t) { this.t = t; } getVideoTracks() { return this.t; } } });
  if (server !== 'never') window.ipopCallVideo.configure(server);   // 'never' = no config loaded yet
  return { v: window.ipopCallVideo };
}

function pc() {
  const SDP = ['v=0', 'm=audio 9 x 111', 'a=mid:0', 'm=video 9 x 96', 'a=mid:1', 'm=video 9 x 96', 'a=mid:2', ''].join('\r\n');
  const list = [{ mid: '0', sender: {} }];
  return { list, getTransceivers: () => list, currentLocalDescription: null,
    addTransceiver(kind, init) { const t = { mid: null, direction: init.direction, currentDirection: null, sender: { async replaceTrack() { } } }; list.push(t); return t; },
    negotiated() { let n = 1; for (const t of list.slice(1)) { t.mid = String(n++); t.currentDirection = 'sendrecv'; } this.currentLocalDescription = { sdp: SDP }; } };
}

test('allowed(): server on (config loaded) AND no opt-out AND (browser or app 2.2.0+)', () => {
  const app220 = { supportsVideo: () => true }, app211 = { getAppVersion: () => '2.1.1' };
  assert.equal(pure.allowed(true, null, undefined), true, 'default for every browser once the config says so');
  assert.equal(pure.allowed(true, '1', undefined), true, 'the old QA switch is harmless');
  assert.equal(pure.allowed(null, null, undefined), false, 'before /api/calls/config: off');
  assert.equal(pure.allowed(null, '1', undefined), false, 'the old QA switch cannot turn it on without the server');
  assert.equal(pure.allowed(false, '1', app220), false, 'kill switch wins over everything');
  assert.equal(pure.allowed(true, '0', undefined), false, 'user / QA opt-out');
  assert.equal(pure.allowed(true, '0', app220), false);
  assert.equal(pure.allowed(true, null, app220), true);
  assert.equal(pure.allowed(true, null, app211), false, 'app 2.1.1: its call service cannot hold the camera');
});

test('configure(): videoEnabled true / missing (older API) = on, false = off, never configured = off', () => {
  assert.equal(app(undefined, null, 'never').v.enabled(), false);
  assert.equal(app(undefined, null, true).v.enabled(), true);
  assert.equal(app(undefined, null, null).v.enabled(), true, 'an API without the field');
  assert.equal(app(undefined, null, false).v.enabled(), false);
  assert.equal(app(undefined, '0', true).v.enabled(), false);
  const { v } = app(undefined, null, true);
  v.configure(false);
  assert.equal(v.enabled(), false, 'the kill switch reaches an open tab with the next config');
});

test('the app 2.2.0: on by default; the app hears camera on and off (once per change)', async () => {
  const told = [];
  const bridge = { supportsVideo: () => true, cameraStarted: () => told.push('started'), cameraStopped: () => told.push('stopped') };
  const { v } = app(bridge, null);
  assert.equal(v.enabled(), true);
  const p = pc();
  v.onPeer(p, 'c1', true, () => { }, () => true);
  assert.equal(p.list.length, 1, 'the first offer is audio only');
  v.peerMedia('c1', '{"cap":true}');
  assert.equal(p.list.length, 3, 'the video slots once the other side can do video');
  p.negotiated(); v.onNegotiated(p);
  await v.setCamera(true);
  await v.setCamera(true);
  await v.setCamera(false);
  assert.deepEqual(told, ['started', 'stopped']);
  await v.setCamera(true);
  v.onEnd(false);   // hang-up with the camera on: the app drops the camera type too
  assert.deepEqual(told, ['started', 'stopped', 'started', 'stopped']);
});

test('off (app 2.1.1, server off, opt-out): a "cap" adds no video slot, the call stays audio only', () => {
  for (const [bridge, stored, server] of [[{ getAppVersion: () => '2.1.1' }, null, true], [undefined, null, false], [undefined, '0', true], [undefined, null, 'never']]) {
    const { v } = app(bridge, stored, server);
    const p = pc();
    v.onPeer(p, 'c1', true, () => { }, () => true);
    v.peerMedia('c1', '{"cap":true}');
    assert.equal(p.list.length, 1);
  }
});
