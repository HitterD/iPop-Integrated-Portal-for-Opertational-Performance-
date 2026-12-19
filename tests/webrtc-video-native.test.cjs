// js/webrtc-video.js in the iPop Android app 2.2.0+: 1:1 video switches itself on there (iPopAndroid.supportsVideo), the
// app hears when the camera turns on / off (its ongoing-call service gets / drops the camera type), and a refused camera
// points at Android Settings. An older app (no supportsVideo) and a plain browser keep the localStorage switch.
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

function app(bridge, stored) {
  const calls = [];
  const window = { iPopAndroid: bridge, localStorage: { getItem: k => (k === 'ipop.call.video' ? stored : null) } };
  let camTrack = null;
  const navigator = { mediaDevices: { getUserMedia: async () => { camTrack = { kind: 'video', id: 'c', stop() { }, contentHint: '', addEventListener() { }, getSettings: () => ({}) }; return { getVideoTracks: () => [camTrack] }; }, enumerateDevices: async () => [] } };
  vm.runInNewContext(fs.readFileSync(file, 'utf8'), { window, navigator, document: { querySelectorAll: () => [] }, console, MediaStream: class { constructor(t) { this.t = t; } getVideoTracks() { return this.t; } } });
  return { v: window.ipopCallVideo, calls };
}

function pc() {
  const SDP = ['v=0', 'm=audio 9 x 111', 'a=mid:0', 'm=video 9 x 96', 'a=mid:1', 'm=video 9 x 96', 'a=mid:2', ''].join('\r\n');
  const list = [{ mid: '0', sender: {} }];
  return { list, getTransceivers: () => list, currentLocalDescription: null,
    addTransceiver(kind, init) { const t = { mid: null, direction: init.direction, currentDirection: null, sender: { async replaceTrack() { } } }; list.push(t); return t; },
    negotiated() { let n = 1; for (const t of list.slice(1)) { t.mid = String(n++); t.currentDirection = 'sendrecv'; } this.currentLocalDescription = { sdp: SDP }; } };
}

test('the app 2.2.0: video on without localStorage; the app hears camera on and off (once per change)', async () => {
  const told = [];
  const bridge = { supportsVideo: () => true, cameraStarted: () => told.push('started'), cameraStopped: () => told.push('stopped') };
  const { v } = app(bridge, null);
  assert.equal(v.enabled(), true);
  const p = pc();
  v.onPeer(p, 'c1', true, () => { });
  assert.equal(p.list.length, 3, 'the video slots are offered');
  p.negotiated(); v.onNegotiated(p);
  await v.setCamera(true);
  await v.setCamera(true);
  await v.setCamera(false);
  assert.deepEqual(told, ['started', 'stopped']);
  await v.setCamera(true);
  v.onEnd(false);   // hang-up with the camera on: the app drops the camera type too
  assert.deepEqual(told, ['started', 'stopped', 'started', 'stopped']);
});

test('the app 2.1.1 (no supportsVideo) and a plain browser keep video off unless switched on', () => {
  assert.equal(app({ getAppVersion: () => '2.1.1' }, null).v.enabled(), false);
  assert.equal(app(undefined, null).v.enabled(), false);
  assert.equal(app(undefined, '1').v.enabled(), true);
  const p = pc();
  app(undefined, null).v.onPeer(p, 'c1', true, () => { });
  assert.equal(p.list.length, 1, 'no video slot offered: the offer stays audio only');
});
