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
  const audio = { mid: '0' }, b = { mid: '2' }, a = { mid: '1' }, dead = { mid: '1', currentDirection: 'stopped' };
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

test('"media" signal: booleans only (cam, screen, paused); junk reads as nothing on', () => {
  assert.deepEqual(pure.parseMedia('{"cam":true,"screen":false}'), { cam: true, screen: false, paused: false, over: false }, 'an older client sends no paused / over');
  assert.deepEqual(pure.parseMedia('{"cam":true,"screen":false,"paused":true}'), { cam: true, screen: false, paused: true, over: false });
  assert.deepEqual(pure.parseMedia('{"cam":false,"screen":true,"over":true}'), { cam: false, screen: true, paused: false, over: true });
  assert.deepEqual(pure.parseMedia('{"cam":"yes","screen":1,"name":"x","paused":"y","over":1}'), { cam: false, screen: false, paused: false, over: false });
  assert.deepEqual(pure.parseMedia('not json'), { cam: false, screen: false, paused: false, over: false });
  assert.deepEqual(pure.parseMedia(null), { cam: false, screen: false, paused: false, over: false });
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

// server: Calls:Video:Enabled as /api/calls/config hands it over (null = not loaded yet); stored: localStorage switch.
function harness(server = true, stored = null) {
  const calls = [];
  const pending = [];
  const opened = [];
  const store = { 'ipop.call.video': stored };
  const window = { localStorage: { getItem: k => (k in store ? store[k] : null) } };
  const navigator = { mediaDevices: {
    getUserMedia: c => new Promise((resolve, reject) => pending.push({ c, resolve: () => { const t = track(); opened.push(t); resolve({ getVideoTracks: () => [t] }); }, reject })),
    enumerateDevices: async () => [],
  } };
  const document = { querySelectorAll: () => [], body: {} };
  vm.runInNewContext(src, { window, navigator, document, console, MediaStream: class { constructor(t) { this.t = t; } getVideoTracks() { return this.t; } } });
  if (server !== null) window.ipopCallVideo.configure(server);
  const notify = (m, ...a) => calls.push([m, ...a.map(plain)]);
  const answerCamera = async () => { const p = pending.shift(); p.resolve(); await new Promise(r => setImmediate(r)); };
  return { v: window.ipopCallVideo, calls, pending, opened, notify, answerCamera, last: m => calls.filter(c => c[0] === m).pop() };
}

test('first offer audio only; the callee says {"cap":true} once; then the caller adds two sendrecv slots and offers once', async () => {
  const h = harness();
  const caller = fakePc({ caller: true });
  const offers = [];
  h.v.onPeer(caller, 'c1', true, h.notify, p => { offers.push(p); return true; });
  assert.equal(caller.list.length, 1, 'no video m-line in the first offer (an iPop before #136 would lose the sound)');
  caller.negotiated('sendrecv'); h.v.onNegotiated(caller);
  assert.equal(h.calls.filter(c => c[0] === 'OnVideoSignal').length, 0, 'the offerer never sends "cap"');
  assert.equal(h.v.state().canVideo, false);
  h.v.peerMedia('other-call', '{"cap":true}');
  assert.equal(caller.list.length, 1, 'a "cap" for another call changes nothing');
  h.v.peerMedia('c1', '{"cap":true}');
  assert.equal(caller.list.length, 3);
  assert.deepEqual(caller.list.slice(1).map(t => t.direction), ['sendrecv', 'sendrecv']);
  assert.equal(offers.length, 1);
  h.v.peerMedia('c1', '{"cap":true}');
  assert.equal(offers.length, 1, 'a second "cap" adds nothing and offers nothing');
  caller.negotiated('sendrecv'); h.v.onNegotiated(caller);
  assert.equal(h.v.state().canVideo, true);

  const a = harness();
  const answerer = fakePc({ caller: false });
  answerer.remoteDescription = { sdp: ['v=0', 'm=audio 9 x 111', 'a=mid:0', ''].join('\r\n') };
  a.v.onPeer(answerer, 'c1', false, a.notify);
  answerer.currentLocalDescription = answerer.remoteDescription;   // audio-only answer
  a.v.onNegotiated(answerer);
  a.v.onNegotiated(answerer);   // ICE restart round
  assert.deepEqual(a.calls.filter(c => c[0] === 'OnVideoSignal'), [['OnVideoSignal', 'c1', '{"cap":true}']]);
});

test('"cap" while an offer is in flight: the slots wait for the next stable moment (no second offer in flight)', () => {
  const h = harness();
  const caller = fakePc({ caller: true });
  const offers = [];
  h.v.onPeer(caller, 'c1', true, h.notify, p => { offers.push(p); return true; });
  caller.signalingState = 'have-local-offer';   // an ICE restart offer is out
  h.v.peerMedia('c1', '{"cap":true}');
  assert.equal(caller.list.length, 1);
  assert.equal(offers.length, 0);
  caller.signalingState = 'stable';
  h.v.onNegotiated(caller);   // its answer came back
  assert.equal(caller.list.length, 3);
  assert.equal(offers.length, 1);
});

test('our video offer lost to their ICE restart (both rolled back): the slots are offered once more, then never again', () => {
  const h = harness();
  const caller = fakePc({ caller: true });
  const offers = [];
  h.v.onPeer(caller, 'c1', true, h.notify, p => { offers.push(p); return true; });
  caller.negotiated('sendrecv'); h.v.onNegotiated(caller);   // the audio-only round
  h.v.peerMedia('c1', '{"cap":true}');
  assert.equal(offers.length, 1, 'the video offer');
  // Their ICE restart offer arrived at the same time: we rolled ours back and answered theirs (audio only, slots unmatched).
  for (const t of caller.list.slice(1)) t.mid = null;
  caller.currentLocalDescription = { sdp: 'v=0\r\nm=audio 9 x 111\r\na=mid:0\r\n' };
  caller.signalingState = 'stable';
  h.v.onNegotiated(caller);
  assert.equal(offers.length, 2, 'the video slots are offered again');
  assert.equal(caller.list.length, 3, 'no extra transceivers');
  caller.negotiated('sendrecv'); h.v.onNegotiated(caller);   // that offer answered: slots have mids now
  assert.equal(h.v.state().canVideo, true);
  h.v.onNegotiated(caller);   // later ICE restart rounds
  assert.equal(offers.length, 2, 'no more offers once negotiated');
});

test('a fresh video offer is not sent twice in the same round', () => {
  const h = harness();
  const caller = fakePc({ caller: true });
  const offers = [];
  h.v.onPeer(caller, 'c1', true, h.notify, p => { offers.push(p); return true; });
  caller.signalingState = 'have-local-offer';
  h.v.peerMedia('c1', '{"cap":true}');   // waits
  caller.signalingState = 'stable';
  h.v.onNegotiated(caller);              // adds the slots and offers (the state is still "stable" right after)
  assert.equal(offers.length, 1);
});

test('video off here (server off / opt-out / no config): no "cap" sent, a "cap" received adds nothing', () => {
  for (const [server, stored] of [[false, null], [true, '0'], [null, null]]) {
    const h = harness(server, stored);
    const answerer = fakePc({ caller: false });
    h.v.onPeer(answerer, 'c1', false, h.notify);
    answerer.currentLocalDescription = { sdp: 'v=0\r\nm=audio 9 x 111\r\na=mid:0\r\n' };
    h.v.onNegotiated(answerer);
    assert.equal(h.calls.filter(c => c[0] === 'OnVideoSignal').length, 0);
    const caller = fakePc({ caller: true });
    h.v.onPeer(caller, 'c2', true, h.notify, () => true);
    h.v.peerMedia('c2', '{"cap":true}');
    assert.equal(caller.list.length, 1);
  }
});

test('callee of a caller that still offers video up front (#136 QA build): answers them sendrecv, no "cap"', async () => {
  const h2 = harness();
  const callee = fakePc({ caller: false });
  h2.v.onPeer(callee, 'c1', false, h2.notify);
  assert.equal(callee.list.length, 1, 'the callee adds nothing before the offer');
  callee.list.push(transceiver('1', 'recvonly'), transceiver('2', 'recvonly'));   // created by setRemoteDescription
  await h2.v.onRemoteOffer(callee);
  assert.deepEqual(callee.list.slice(1).map(t => t.direction), ['sendrecv', 'sendrecv']);
  callee.negotiated('sendrecv'); h2.v.onNegotiated(callee);
  assert.equal(h2.calls.filter(c => c[0] === 'OnVideoSignal' && c[2].includes('cap')).length, 0);
});

test('capability: a new peer unlocks video and gets our state once; an old peer keeps it off', () => {
  const h = harness();
  const pc = fakePc({ caller: true });
  h.v.onPeer(pc, 'c1', true, h.notify, () => true); h.v.peerMedia('c1', '{"cap":true}');
  pc.negotiated('sendrecv');
  h.v.onNegotiated(pc);
  assert.equal(h.last('OnVideoState')[1].canVideo, true);
  assert.deepEqual(h.calls.filter(c => c[0] === 'OnVideoSignal'), [['OnVideoSignal', 'c1', '{"cam":false,"screen":false,"paused":false}']]);
  h.v.onNegotiated(pc);   // ICE restart round: no second "media"
  assert.equal(h.calls.filter(c => c[0] === 'OnVideoSignal').length, 1);

  const old = harness();
  const pc2 = fakePc({ caller: true });
  old.v.onPeer(pc2, 'c2', true, old.notify, () => true); old.v.peerMedia('c2', '{"cap":true}');
  pc2.negotiated('sendonly');   // the older iPop answered recvonly
  old.v.onNegotiated(pc2);
  assert.equal(old.v.state().canVideo, false);
  assert.equal(old.calls.filter(c => c[0] === 'OnVideoSignal').length, 0);
});

async function connected() {
  const h = harness();
  const pc = fakePc({ caller: true });
  h.v.onPeer(pc, 'c1', true, h.notify, () => true); h.v.peerMedia('c1', '{"cap":true}');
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
  assert.equal(h.last('OnVideoSignal')[2], '{"cam":true,"screen":false,"paused":false}');
  assert.equal(h.v.state().cameraOn, true);
  const track1 = cam.sender.track;

  await h.v.setCamera(false);
  assert.equal(cam.sender.track, null);
  assert.equal(track1.stopped, true);
  assert.equal(h.last('OnVideoSignal')[2], '{"cam":false,"screen":false,"paused":false}');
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
  h.v.onPeer(pc, 'c1', true, h.notify, () => true); h.v.peerMedia('c1', '{"cap":true}');
  await new Promise(r => setImmediate(r));
  assert.ok(pc.list[1].sender.track, 'camera put on the new camera sender');

  h.v.onEnd(false);   // the call really ends
  assert.equal(h.v.state().cameraOn, false);
});

test('peer media: only for this call; the peer camera shows only when video is possible', async () => {
  const { h } = await connected();
  h.v.peerMedia('other-call', '{"cam":true}');
  assert.equal(h.v.state().peerCameraOn, false);
  h.v.peerMedia('c1', '{"cam":true,"screen":false,"paused":false}');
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
  h.v.onPeer(pc, 'c1', true, h.notify, () => true); h.v.peerMedia('c1', '{"cap":true}');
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

test('video off (no config yet): no video transceiver, callee keeps video recvonly, no "media", no camera prompt', async () => {
  const h = harness(null);
  const caller = fakePc({ caller: true });
  h.v.onPeer(caller, 'c1', true, h.notify, () => true); h.v.peerMedia('c1', '{"cap":true}');
  assert.equal(caller.list.length, 1, 'offer stays audio only');

  const callee = fakePc({ caller: false });
  h.v.onPeer(callee, 'c2', false, h.notify);
  callee.list.push(transceiver('1', 'recvonly'), transceiver('2', 'recvonly'));   // a caller offered video
  await h.v.onRemoteOffer(callee);
  assert.deepEqual(callee.list.slice(1).map(t => t.direction), ['recvonly', 'recvonly']);
  callee.negotiated('recvonly');
  h.v.onNegotiated(callee);
  assert.equal(h.v.state().canVideo, false);
  assert.equal(h.v.state().enabled, false);
  assert.equal(h.calls.filter(c => c[0] === 'OnVideoSignal').length, 0);
  assert.equal(plain(await h.v.setCamera(true)).code, 'disabled');
  assert.equal(h.pending.length, 0);
});

// ---------- the audio element of a callee, old (no kind filter) and new ----------
// Runs the real webrtc-audio.js as the callee. "Old" = the same file without the kind filter line, which is exactly the
// ontrack of iPop before this change (main 00bc4bd0 webrtc-audio.js:510-514). The offer is what a caller with this
// change sends first (always audio only), or audio + 2 video m-lines (what an up-front video offer would be; this
// change adds them only after the peer's "cap", which an old callee never sends). Chromium fires ontrack once per
// receiving m-line, in SDP order; the last stream the old code sees ends up on #ipop-remote-audio.
const AUDIO_SRC = fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot/js/webrtc-audio.js'), 'utf8');
const FILTER = "if (event.track && event.track.kind === 'video') { video().onTrack(event, peerConnection); return; }";

async function calleeAudio({ old, offerVideo }) {
  const src = old ? AUDIO_SRC.replace(FILTER, '') : AUDIO_SRC;
  assert.notEqual(src.includes(FILTER), !!old, 'the kind filter line is where the test expects it');
  let pcInstance = null;
  const audioEl = { style: {}, play: () => Promise.resolve(), pause() { }, setSinkId: () => Promise.resolve(), srcObject: null };
  const timers = [];
  const window = { isSecureContext: true, AudioContext: class { constructor() { this.state = 'running'; } createMediaStreamSource() { return { connect() { }, disconnect() { } }; } createAnalyser() { return { fftSize: 0, getByteTimeDomainData() { } }; } } };
  const document = { querySelectorAll: () => [], getElementById: id => (id === 'ipop-remote-audio' && audioEl.attached ? audioEl : null),
    createElement: () => audioEl, body: { appendChild: el => { el.attached = true; } }, addEventListener() { } };
  const mic = { kind: 'audio', enabled: true, readyState: 'live', stop() { } };
  const navigator = { mediaDevices: { getUserMedia: async () => ({ getAudioTracks: () => [mic], getTracks: () => [mic] }) } };
  vm.runInNewContext(src, { window, navigator, document, console: { warn() { }, error() { }, debug() { }, log() { } },
    MediaStream: class { constructor(t) { this.t = t; } getAudioTracks() { return this.t.filter(x => x.kind === 'audio'); } getVideoTracks() { return this.t.filter(x => x.kind === 'video'); } },
    RTCPeerConnection: class { constructor() { pcInstance = this; } addTrack() { } addTransceiver() { } close() { } getSenders() { return []; } getTransceivers() { return []; } },
    setTimeout: (f, ms) => { timers.push(f); return timers.length; }, clearTimeout() { }, setInterval: () => 1, clearInterval() { },
    requestAnimationFrame: () => 1 });
  await window.ipopAudio.initCall('c1', false, { invokeMethodAsync: () => Promise.resolve() });
  const stream = kind => ({ getAudioTracks: () => kind === 'audio' ? [{ kind }] : [], getVideoTracks: () => kind === 'video' ? [{ kind }] : [], kind });
  const lines = offerVideo ? ['audio', 'video', 'video'] : ['audio'];
  for (const kind of lines) pcInstance.ontrack({ track: { kind }, streams: [stream(kind)], transceiver: { mid: kind } });
  const playing = audioEl.srcObject;
  window.ipopAudio.endCall();
  return playing;
}

test('old callee + the first offer (audio only): the old ontrack keeps the caller\'s audio', async () => {
  const s = await calleeAudio({ old: true, offerVideo: false });
  assert.equal(s.kind, 'audio');
});

test('old callee + an up-front video offer: the old ontrack puts a video-only stream on the audio element (why video waits for "cap")', async () => {
  const s = await calleeAudio({ old: true, offerVideo: true });
  assert.equal(s.kind, 'video');   // reproduces the review finding: the old callee hears nothing
});

test('new callee + caller offering video: the audio element keeps the audio stream', async () => {
  const s = await calleeAudio({ old: false, offerVideo: true });
  assert.equal(s.kind, 'audio');
});

test('Meeting settings camera pick: camera on = the track is swapped on the same sender; camera off = used next time', async () => {
  const { h, cam } = await connected();
  assert.deepEqual(plain(await h.v.selectCamera('cam2')), { ok: true });   // camera off: remembered only
  assert.equal(h.pending.length, 0);
  const on = h.v.setCamera(true);
  await h.answerCamera();
  await on;
  assert.deepEqual(plain(h.opened.length), 1);
  const first = cam.sender.track;
  const pick = h.v.selectCamera('cam3');
  await h.answerCamera();
  assert.equal((await pick).ok, true);
  assert.equal(first.stopped, true, 'the old camera stops first (phones refuse two open cameras)');
  assert.notEqual(cam.sender.track, first);
  assert.equal(cam.sender.track, h.opened[1]);
});

test('a camera pick that fails leaves the camera off and the sender empty', async () => {
  const { h, cam } = await connected();
  const on = h.v.setCamera(true);
  await h.answerCamera();
  await on;
  const pick = h.v.selectCamera('gone');
  const p = h.pending.shift();
  p.reject(Object.assign(new Error('x'), { name: 'NotFoundError' }));
  assert.equal((await pick).ok, false);
  assert.equal(h.v.state().cameraOn, false);
  assert.equal(cam.sender.track, null);
});
