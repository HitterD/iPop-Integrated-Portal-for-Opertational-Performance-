// js/webrtc-share.js (+ the share plumbing in webrtc-video.js): screen share in 1:1 calls on the pre-negotiated second
// video slot. Pure helpers from require(); the stateful part runs both scripts in one vm with fake transceivers.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const shareFile = path.join(__dirname, '../src/IPop.Web/wwwroot/js/webrtc-share.js');
const videoFile = path.join(__dirname, '../src/IPop.Web/wwwroot/js/webrtc-video.js');
const pure = require(shareFile);
const video = require(videoFile);
const plain = x => JSON.parse(JSON.stringify(x));

test('preset: 1080p, 15 fps, no device audio, never the call tab itself', () => {
  const c = pure.displayConstraints();
  assert.equal(c.audio, false);
  assert.equal(c.systemAudio, 'exclude');
  assert.equal(c.selfBrowserSurface, 'exclude');
  assert.deepEqual(c.video.frameRate, { ideal: 15, max: 15 });
  assert.equal(c.video.width.max, 1920);
  assert.equal(c.video.height.max, 1080);
});

test('sender tuning: every encoding capped at 2.5 Mbps / 15 fps and the resolution kept on a tight link', () => {
  const t = pure.tuneParams({ transactionId: 'x', encodings: [{ active: true }, { active: true, scaleResolutionDownBy: 2 }] });
  assert.equal(t.transactionId, 'x');
  assert.equal(t.degradationPreference, 'maintain-resolution');
  assert.deepEqual(t.encodings.map(e => [e.maxBitrate, e.maxFramerate]), [[2500000, 15], [2500000, 15]]);
  assert.equal(t.encodings[1].scaleResolutionDownBy, 2);
  assert.deepEqual(pure.tuneParams({}).encodings, [{ maxBitrate: 2500000, maxFramerate: 15 }]);
});

test('support: computer browsers yes; phones, tablets, iOS and old engines no; the Android app = native', () => {
  const desk = { native: false, getDisplayMedia: true, mobile: false, coarse: false };
  assert.equal(pure.support(desk), 'yes');
  assert.equal(pure.support({ ...desk, getDisplayMedia: false }), 'no');
  assert.equal(pure.support({ ...desk, mobile: true }), 'no');
  assert.equal(pure.support({ ...desk, coarse: true }), 'no');
  assert.equal(pure.support({ ...desk, native: true }), 'native');
});

test('one screen at a time: only the other side STARTING a share while I share stops mine', () => {
  assert.equal(video.shareYields(false, true, true), true);
  assert.equal(video.shareYields(true, true, true), false, 'they were already sharing (a repeat signal)');
  assert.equal(video.shareYields(false, true, false), false, 'I am not sharing');
  assert.equal(video.shareYields(false, false, true), false);
});

test('a share started after seeing mine replaces mine even inside the race window (over)', () => {
  // A (wins ties) started 2 s ago; B saw A's screen, then shared: B's signal says over, so A yields, not "tie, I keep it".
  assert.equal(video.shareYields(false, true, true, true, true, true), true);
  assert.equal(video.shareYields(false, true, true, true, true, false), false, 'a real race (neither saw the other): the tie winner keeps it');
  assert.equal(video.shareYields(true, true, true, true, true, true), false, 'a repeat signal changes nothing');
  assert.equal(video.shareYields(false, true, false, true, false, true), false, 'I am not sharing');
});

test('pinch / drag stays inside the picture; the mini-map box follows', () => {
  assert.deepEqual(pure.clampPan(0.5, 10, 10, 300, 200), { scale: 1, x: 0, y: 0 });
  assert.deepEqual(pure.clampPan(9, -5000, -5000, 300, 200), { scale: 4, x: -900, y: -600 });
  assert.deepEqual(pure.clampPan(2, 50, -100, 300, 200), { scale: 2, x: 0, y: -100 });
  assert.deepEqual(pure.miniRect({ scale: 2, x: -150, y: -100 }, 300, 200), { left: 25, top: 25, width: 50, height: 50 });
  assert.deepEqual(pure.miniRect({ scale: 1, x: 0, y: 0 }, 300, 200), { left: 0, top: 0, width: 100, height: 100 });
});

// ---------- stateful ----------
const SDP = ['v=0', 'm=audio 9 x 111', 'a=mid:0', 'm=video 9 x 96', 'a=mid:1', 'm=video 9 x 96', 'a=mid:2', ''].join('\r\n');

function screenTrack() {
  const t = { kind: 'video', id: 's' + Math.random(), stopped: false, contentHint: '', listeners: {},
    stop() { this.stopped = true; }, addEventListener(type, fn) { this.listeners[type] = fn; }, getSettings: () => ({}) };
  return t;
}

function sender() {
  return { track: null, params: null, async replaceTrack(t) { this.track = t; },
    getParameters() { return { encodings: [{ active: true }] }; }, async setParameters(p) { this.params = p; } };
}

function pc() {
  const list = [{ mid: '0', sender: {} }];
  return {
    list,
    addTransceiver(kind, init) { const t = { mid: null, direction: init.direction, currentDirection: null, sender: sender() }; list.push(t); return t; },
    getTransceivers: () => list,
    remoteDescription: null, localDescription: null, currentLocalDescription: null,
    negotiated() { let n = 1; for (const t of list.slice(1)) { t.mid = String(n++); t.currentDirection = 'sendrecv'; } this.currentLocalDescription = { sdp: SDP }; },
  };
}

function harness({ getDisplayMedia } = {}) {
  const calls = [];
  const pending = [];
  const window = { localStorage: { getItem: k => (k === 'ipop.call.video' ? '1' : null) },
    matchMedia: q => ({ matches: q.includes('fine') }) };
  const navigator = { userAgent: 'Mozilla/5.0 (Windows NT 10.0) Chrome/140', mediaDevices: {
    getUserMedia: async () => { throw new Error('no camera here'); },
    enumerateDevices: async () => [],
    getDisplayMedia: getDisplayMedia || (() => new Promise((resolve, reject) => pending.push({
      resolve: () => { const t = screenTrack(); resolve({ getVideoTracks: () => [t], getAudioTracks: () => [] }); return t; }, reject,
    }))),
  } };
  const ctx = { window, navigator, document: { querySelectorAll: () => [] }, console, MediaStream: class { constructor(t) { this.t = t; } getVideoTracks() { return this.t; } } };
  vm.runInNewContext(fs.readFileSync(videoFile, 'utf8'), ctx);
  vm.runInNewContext(fs.readFileSync(shareFile, 'utf8'), ctx);
  window.ipopCallVideo.configure(true);   // /api/calls/config: video allowed
  const notify = (m, ...a) => calls.push([m, ...a.map(plain)]);
  const p = pc();
  window.ipopCallVideo.onPeer(p, 'c1', true, notify, () => true); window.ipopCallVideo.peerMedia('c1', '{"cap":true}');
  p.negotiated();
  window.ipopCallVideo.onNegotiated(p);
  const answer = async () => { const t = pending.shift().resolve(); await new Promise(r => setImmediate(r)); await new Promise(r => setImmediate(r)); return t; };
  return { v: window.ipopCallVideo, s: window.ipopCallShare, pc: p, screen: p.list[2], calls, pending, answer, signals: () => calls.filter(c => c[0] === 'OnVideoSignal').map(c => c[2]) };
}

test('share: screen track on the second slot (no renegotiation), tuned, "media" says screen:true', async () => {
  const h = harness();
  assert.equal(h.s.support(), 'yes');
  const started = h.s.start();
  const t = await h.answer();
  assert.equal(plain(await started).ok, true);
  assert.equal(h.screen.sender.track, t);
  assert.equal(t.contentHint, 'detail');
  assert.equal(h.screen.sender.params.degradationPreference, 'maintain-resolution');
  assert.equal(h.screen.sender.params.encodings[0].maxBitrate, 2500000);
  assert.equal(h.signals().pop(), '{"cam":false,"screen":true,"paused":false}');
  assert.equal(h.v.state().sharing, true);
  assert.equal(h.pc.list[1].sender.track, null, 'the camera slot is untouched');
});

test('closing the browser picker is a cancel, not an error', async () => {
  const h = harness({ getDisplayMedia: async () => { throw Object.assign(new Error('Permission denied'), { name: 'NotAllowedError' }); } });
  assert.deepEqual(plain(await h.s.start()), { ok: false, code: 'cancelled', message: null });
  assert.equal(h.v.state().sharing, false);
});

test('the browser\'s own "Stop sharing" bar (track ended) clears the share and tells the other side', async () => {
  const h = harness();
  const started = h.s.start();
  const t = await h.answer();
  await started;
  t.listeners.ended();
  await new Promise(r => setImmediate(r));
  assert.equal(h.v.state().sharing, false);
  assert.equal(h.screen.sender.track, null);
  assert.equal(t.stopped, true);
  assert.equal(h.signals().pop(), '{"cam":false,"screen":false,"paused":false}');
});

test('hanging up while the picker is open never leaves the screen shared', async () => {
  const h = harness();
  const started = h.s.start();
  h.v.onEnd(false);
  const t = await h.answer();
  assert.equal(plain(await started).ok, false);
  assert.equal(t.stopped, true);
  assert.equal(h.v.state().sharing, false);
});

test('the other side starts sharing while I share: mine stops and the call screen is told', async () => {
  const h = harness();
  const started = h.s.start();
  const t = await h.answer();
  await started;
  h.v.peerMedia('c1', '{"cam":false,"screen":true,"paused":false}');
  await new Promise(r => setImmediate(r));
  assert.equal(t.stopped, true);
  assert.equal(h.v.state().sharing, false);
  assert.equal(h.v.state().peerSharing, true);
  assert.ok(h.calls.some(c => c[0] === 'OnShareReplaced'));
  assert.equal(h.signals().pop(), '{"cam":false,"screen":false,"paused":false}');
});

test('replace, not race: I share after seeing theirs -> "over"; the tie winner still yields to an "over" share', async () => {
  // B's side: A's screen is on, then B shares: B's signal says over:true.
  const b = harness();
  b.v.peerMedia('c1', '{"cam":false,"screen":true,"paused":false}');
  const started = b.s.start();
  await b.answer();
  await started;
  assert.equal(b.signals().pop(), '{"cam":false,"screen":true,"paused":false,"over":true}');
  // A's side: A wins ties and started a moment ago; B's over share still replaces A's (reproduced live: both kept sharing).
  const a = harness();
  a.v.setShareRank(true);
  const s2 = a.s.start();
  const t = await a.answer();
  await s2;
  a.v.peerMedia('c1', '{"cam":false,"screen":true,"paused":false,"over":true}');
  await new Promise(r => setImmediate(r));
  assert.equal(t.stopped, true);
  assert.equal(a.v.state().sharing, false);
  assert.ok(a.calls.some(c => c[0] === 'OnShareReplaced'));
});

test('"over" ends with the share: a later share after theirs stopped is not a replace', async () => {
  const b = harness();
  b.v.peerMedia('c1', '{"cam":false,"screen":true,"paused":false}');
  let started = b.s.start(); const t = await b.answer(); await started;
  assert.match(b.signals().pop(), /"over":true/);
  await b.v.clearScreen(t);                                            // I stop
  b.v.peerMedia('c1', '{"cam":false,"screen":false,"paused":false}');   // they stop too
  started = b.s.start(); await b.answer(); await started;
  assert.equal(b.signals().pop(), '{"cam":false,"screen":true,"paused":false}');
});

test('rejoin / ICE rebuild keeps the share and puts it on the new connection; a real hang-up stops it', async () => {
  const h = harness();
  const started = h.s.start();
  const t = await h.answer();
  await started;
  h.v.onEnd(true);
  assert.equal(h.v.state().sharing, true);
  const p2 = pc();
  h.v.onPeer(p2, 'c1', true, () => { }, () => true); h.v.peerMedia('c1', '{"cap":true}');
  await new Promise(r => setImmediate(r));
  assert.equal(p2.list[2].sender.track, t);
  h.v.onEnd(false);
  assert.equal(t.stopped, true);
  assert.equal(h.v.state().sharing, false);
});

test('Add person (group audio): stopAll ends the share too', async () => {
  const h = harness();
  const started = h.s.start();
  const t = await h.answer();
  await started;
  assert.equal(h.v.stopAll(), true);
  assert.equal(t.stopped, true);
});
