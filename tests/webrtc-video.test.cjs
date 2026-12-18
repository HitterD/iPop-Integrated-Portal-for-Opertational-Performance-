// js/webrtc-video.js: camera for 1:1 calls on the audio's own peer connection, without renegotiation.
// Pure helpers (SDP slot mapping, old-peer detection, "media" signal parsing, flip order) run from require();
// the stateful part runs in a vm with fake transceivers, getUserMedia and DOM.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const file = path.join(__dirname, '../src/IPop.Web/wwwroot/js/webrtc-video.js');
const src = fs.readFileSync(file, 'utf8');
const pure = require(file);
const plain = x => JSON.parse(JSON.stringify(x));

const SDP = ['v=0', 'm=audio 9 UDP/TLS/RTP/SAVPF 111', 'a=mid:0', 'a=sendrecv',
  'm=video 9 UDP/TLS/RTP/SAVPF 96', 'a=mid:1', 'm=video 9 UDP/TLS/RTP/SAVPF 96', 'a=mid:2', ''].join('\r\n');

test('video slots: the video m-lines in SDP order are [camera, screen], audio is skipped', () => {
  assert.deepEqual(pure.videoMids(SDP), ['1', '2']);
  assert.deepEqual(pure.videoMids('v=0\r\nm=audio 9 x 111\r\na=mid:0\r\n'), []);   // an older iPop offers audio only
  assert.deepEqual(pure.videoMids(null), []);
});

test('transceiver mapping follows the mids, never the creation order', () => {
  const audio = { mid: '0' }, b = { mid: '2' }, a = { mid: '1' }, dead = { mid: '1', stopped: true };
  const slots = pure.pickSlots([dead, audio, b, a], ['1', '2']);
  assert.equal(slots.camera, a);
  assert.equal(slots.screen, b);
  assert.deepEqual(pure.pickSlots([audio], []), { camera: null, screen: null });
});

test('old peer: recvonly answer (we see sendonly) or no video m-line means no video', () => {
  assert.equal(pure.peerCanVideo({ camera: { currentDirection: 'sendrecv' } }), true);
  assert.equal(pure.peerCanVideo({ camera: { currentDirection: 'sendonly' } }), false);
  assert.equal(pure.peerCanVideo({ camera: { currentDirection: null } }), false);
  assert.equal(pure.peerCanVideo({ camera: null, screen: null }), false);
});

test('"media" signal: two booleans only; junk reads as nothing on', () => {
  assert.deepEqual(pure.parseMedia('{"cam":true,"screen":false}'), { cam: true, screen: false });
  assert.deepEqual(pure.parseMedia('{"cam":"yes","screen":1,"name":"x"}'), { cam: false, screen: false });
  assert.deepEqual(pure.parseMedia('not json'), { cam: false, screen: false });
  assert.deepEqual(pure.parseMedia(null), { cam: false, screen: false });
});

test('flip goes to the next camera and wraps; one camera = nothing to flip to', () => {
  const cams = [{ deviceId: 'a' }, { deviceId: 'b' }, { deviceId: 'c' }];
  assert.equal(pure.nextCameraId(cams, 'a'), 'b');
  assert.equal(pure.nextCameraId(cams, 'c'), 'a');
  assert.equal(pure.nextCameraId(cams, 'unknown'), 'a');
  assert.equal(pure.nextCameraId([{ deviceId: 'a' }], 'a'), null);
});

test('camera errors say what to do', () => {
  assert.equal(pure.cameraError({ name: 'NotAllowedError' }).code, 'denied');
  assert.equal(pure.cameraError({ name: 'NotReadableError' }).code, 'busy');
  assert.equal(pure.cameraError({ name: 'NotFoundError' }).code, 'no-device');
});

// ---------- stateful: fake browser ----------

function track(kind = 'video', facingMode = 'user') {
  return { kind, id: 't' + Math.random(), stopped: false, facingMode, contentHint: '', stop() { this.stopped = true; },
    getSettings() { return { facingMode: this.facingMode, deviceId: 'cam1' }; }, addEventListener() { } };
}

function transceiver(mid, direction = 'sendrecv') {
  return { mid, direction, currentDirection: null, stopped: false,
    sender: { track: null, replaced: [], async replaceTrack(t) { this.track = t; this.replaced.push(t); } } };
}

function fakePc({ caller }) {
  const list = [{ mid: '0', direction: 'sendrecv', sender: {} }];
  return {
    list,
    addTransceiver(kind, init) { const t = transceiver(null, init.direction); list.push(t); return t; },
    getTransceivers: () => list,
    remoteDescription: caller ? null : { sdp: SDP },
    localDescription: null, currentLocalDescription: null,
    negotiated(dir) {   // what offer/answer leaves behind: mids assigned, directions settled
      let n = 1;
      for (const t of list.slice(1)) { t.mid = String(n++); t.currentDirection = dir; }
      this.currentLocalDescription = { sdp: SDP };
    },
  };
}

function harness() {
  const calls = [];
  const pending = [];
  const opened = [];
    const window = {};
  const navigator = { mediaDevices: {
    getUserMedia: c => new Promise((resolve, reject) => pending.push({ c, resolve: () => { const t = track(); opened.push(t); resolve({ getVideoTracks: () => [t] }); }, reject })),
    enumerateDevices: async () => [],
  } };
  const document = { querySelectorAll: () => [], body: {} };
  vm.runInNewContext(src, { window, navigator, document, console, MediaStream: class { constructor(t) { this.t = t; } getVideoTracks() { return this.t; } } });
  const notify = (m, ...a) => calls.push([m, ...a.map(plain)]);
  const answerCamera = async () => { const p = pending.shift(); p.resolve(); await new Promise(r => setImmediate(r)); };
  return { v: window.ipopCallVideo, calls, pending, opened, notify, answerCamera, last: m => calls.filter(c => c[0] === m).pop() };
}

test('caller: two sendrecv video transceivers before the first offer; callee answers them sendrecv', async () => {
  const h = harness();
  const caller = fakePc({ caller: true });
  h.v.onPeer(caller, 'c1', true, h.notify);
  assert.equal(caller.list.length, 3);
  assert.deepEqual(caller.list.slice(1).map(t => t.direction), ['sendrecv', 'sendrecv']);

  const h2 = harness();
  const callee = fakePc({ caller: false });
  h2.v.onPeer(callee, 'c1', false, h2.notify);
  assert.equal(callee.list.length, 1, 'the callee adds nothing before the offer');
  callee.list.push(transceiver('1', 'recvonly'), transceiver('2', 'recvonly'));   // created by setRemoteDescription
  await h2.v.onRemoteOffer(callee);
  assert.deepEqual(callee.list.slice(1).map(t => t.direction), ['sendrecv', 'sendrecv']);
});

test('capability: a new peer unlocks video and gets our state once; an old peer keeps it off', () => {
  const h = harness();
  const pc = fakePc({ caller: true });
  h.v.onPeer(pc, 'c1', true, h.notify);
  pc.negotiated('sendrecv');
  h.v.onNegotiated(pc);
  assert.equal(h.last('OnVideoState')[1].canVideo, true);
  assert.deepEqual(h.calls.filter(c => c[0] === 'OnVideoSignal'), [['OnVideoSignal', 'c1', '{"cam":false,"screen":false}']]);
  h.v.onNegotiated(pc);   // ICE restart round: no second "media"
  assert.equal(h.calls.filter(c => c[0] === 'OnVideoSignal').length, 1);

  const old = harness();
  const pc2 = fakePc({ caller: true });
  old.v.onPeer(pc2, 'c2', true, old.notify);
  pc2.negotiated('sendonly');   // the older iPop answered recvonly
  old.v.onNegotiated(pc2);
  assert.equal(old.v.state().canVideo, false);
  assert.equal(old.calls.filter(c => c[0] === 'OnVideoSignal').length, 0);
});

async function connected() {
  const h = harness();
  const pc = fakePc({ caller: true });
  h.v.onPeer(pc, 'c1', true, h.notify);
  pc.negotiated('sendrecv');
  h.v.onNegotiated(pc);
  return { h, pc, cam: pc.list[1] };
}

test('camera on = replaceTrack on the camera sender (no renegotiation) + "media" {cam:true}; off = null', async () => {
  const { h, cam } = await connected();
  const on = h.v.setCamera(true);
  await h.answerCamera();
  assert.deepEqual(plain(await on), { ok: true });
  assert.ok(cam.sender.track, 'camera track on the sender');
  assert.equal(h.last('OnVideoSignal')[2], '{"cam":true,"screen":false}');
  assert.equal(h.v.state().cameraOn, true);
  const track1 = cam.sender.track;

  await h.v.setCamera(false);
  assert.equal(cam.sender.track, null);
  assert.equal(track1.stopped, true);
  assert.equal(h.last('OnVideoSignal')[2], '{"cam":false,"screen":false}');
});

test('generation: hanging up while the camera prompt is open never leaves the camera on', async () => {
  const { h, cam } = await connected();
  const on = h.v.setCamera(true);
  h.v.onEnd(false);   // call over while the prompt is open
  await h.answerCamera();
  assert.equal(plain(await on).ok, false);
  assert.equal(h.opened[0].stopped, true, 'the late camera is stopped at once');
  assert.equal(h.v.state().cameraOn, false);
  assert.equal(cam.sender.track, null);
});

test('generation: off pressed while the prompt is open wins', async () => {
  const { h, cam } = await connected();
  const on = h.v.setCamera(true);
  await h.v.setCamera(false);
  await h.answerCamera();
  assert.equal(plain(await on).ok, false);
  assert.equal(h.opened[0].stopped, true);
  assert.equal(h.v.state().cameraOn, false);
  assert.equal(cam.sender.track, null);
});

test('same call carries on (rejoin): the camera stays open and goes onto the new connection', async () => {
  const { h } = await connected();
  const on = h.v.setCamera(true);
  await h.answerCamera();
  await on;
  h.v.onEnd(true);
  assert.equal(h.v.state().cameraOn, true, 'kept for the rebuilt connection');
  assert.equal(h.v.state().canVideo, false, 'until the new connection is negotiated');
  const pc = fakePc({ caller: true });
  h.v.onPeer(pc, 'c1', true, h.notify);
  await new Promise(r => setImmediate(r));
  assert.ok(pc.list[1].sender.track, 'camera put on the new camera sender');

  h.v.onEnd(false);   // the call really ends
  assert.equal(h.v.state().cameraOn, false);
});

test('peer media: only for this call; the peer camera shows only when video is possible', async () => {
  const { h } = await connected();
  h.v.peerMedia('other-call', '{"cam":true}');
  assert.equal(h.v.state().peerCameraOn, false);
  h.v.peerMedia('c1', '{"cam":true,"screen":false}');
  assert.equal(h.v.state().peerCameraOn, true);
  h.v.onEnd(true);   // reconnecting: the peer tells us again after the new negotiation
  assert.equal(h.v.state().peerCameraOn, false);
});

test('Add person (LiveKit audio): stopAll closes the camera and says it was on', async () => {
  const { h } = await connected();
  assert.equal(h.v.stopAll(), false);
  const on = h.v.setCamera(true);
  await h.answerCamera();
  await on;
  assert.equal(h.v.stopAll(), true);
  assert.equal(h.v.state().cameraOn, false);
});

test('camera cannot start before the peer is known to support video', async () => {
  const h = harness();
  const pc = fakePc({ caller: true });
  h.v.onPeer(pc, 'c1', true, h.notify);
  const res = plain(await h.v.setCamera(true));
  assert.equal(res.ok, false);
  assert.equal(res.message, 'This person needs to update iPop.');
  assert.equal(h.pending.length, 0, 'no camera prompt');
});

test('webrtc-audio.js: a "media" signal never builds a peer connection (older and newer clients alike)', async () => {
  const audioSrc = fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot/js/webrtc-audio.js'), 'utf8');
  let built = 0;
  const window = { isSecureContext: true, AudioContext: class { constructor() { this.state = 'running'; } } };
  const navigator = { mediaDevices: { getUserMedia: async () => ({ getAudioTracks: () => [], getTracks: () => [] }) } };
  vm.runInNewContext(audioSrc, { window, navigator, document: { querySelectorAll: () => [], getElementById: () => null },
    RTCPeerConnection: class { constructor() { built++; } }, console, setTimeout, clearTimeout, setInterval, clearInterval });
  await window.ipopAudio.handleSignal('c1', 'media', '{"cam":true}');
  assert.equal(built, 0);
});
