// "Couldn't process the call signal (answer): ... The order of m-lines in answer doesn't match order in offer": an answer to
// an OLDER offer applied to a newer one. Seen after both sides reloaded: the lower tab resent its offer (CallState.Glare.cs),
// the other side answered both copies, and the second (audio-only) answer reached the offerer after it had already added
// the video slots and offered again. Two real copies of js/webrtc-audio.js + js/webrtc-video.js, each in its own vm, with a
// fake RTCPeerConnection that keeps transceivers and m-lines and rejects a mismatched answer exactly like Chromium.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const AUDIO = fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot/js/webrtc-audio.js'), 'utf8');
const VIDEO = fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot/js/webrtc-video.js'), 'utf8');
const MLINE_ERROR = "Failed to set remote answer sdp: The order of m-lines in answer doesn't match order in offer. Rejecting answer.";

const lines = sdp => (sdp.match(/^m=\w+ [^\r\n]*\r\na=mid:\S+/gm) || []).map(l => l.split(' ')[0].slice(2) + ':' + /a=mid:(\S+)/.exec(l)[1]);
function tx(kind, direction = 'sendrecv') {
  return { kind, mid: null, direction, currentDirection: null, receiver: { track: { kind } },
    sender: { track: null, async replaceTrack(t) { this.track = t; }, getParameters: () => ({ encodings: [{}] }), async setParameters() { } } };
}

class ChromiumLikePc {
  constructor(name) {
    this.name = name; this.n = 0; this.tx = []; this.signalingState = 'stable'; this.connectionState = 'new';
    this.localDescription = null; this.remoteDescription = null; this.currentLocalDescription = null; this.currentRemoteDescription = null;
  }
  addTrack() { const t = tx('audio'); this.tx.push(t); return t.sender; }
  addTransceiver(kind, init) { const t = tx(kind, init && init.direction); this.tx.push(t); return t; }
  getTransceivers() { return this.tx; }
  getSenders() { return this.tx.map(t => t.sender); }
  close() { this.signalingState = 'closed'; }
  async getStats() { return new Map(); }
  sdp(list) { return `v=0\r\na=ice-ufrag:${this.name}\r\n` + list.map(t => `m=${t.kind} 9 UDP/TLS/RTP/SAVPF 0\r\na=mid:${t.mid}\r\n`).join(''); }
  async createOffer() { this.tx.forEach((t, i) => { if (t.mid === null) t.mid = String(i); }); return { type: 'offer', sdp: this.sdp(this.tx) }; }
  async createAnswer() { return { type: 'answer', sdp: this.sdp(lines(this.remoteDescription.sdp).map(l => this.tx.find(t => t.mid === l.split(':')[1]))) }; }
  async setLocalDescription(d) {
    if (d.type === 'rollback') { this.localDescription = this.currentLocalDescription; this.signalingState = 'stable'; return; }
    if (d.type === 'offer') { this.localDescription = d; this.signalingState = 'have-local-offer'; return; }
    if (this.signalingState !== 'have-remote-offer') throw new Error('answer in ' + this.signalingState);
    this.localDescription = d; this.settle();
  }
  async setRemoteDescription(d) {
    if (Object.keys(d).some(k => k !== 'type' && k !== 'sdp')) throw new TypeError('unexpected field in the description');
    if (d.type === 'offer') {
      for (const l of lines(d.sdp)) { const [kind, mid] = l.split(':'); if (!this.tx.some(t => t.mid === mid)) { const t = tx(kind, 'recvonly'); t.mid = mid; this.tx.push(t); } }
      this.remoteDescription = d; this.signalingState = 'have-remote-offer'; return;
    }
    if (this.signalingState !== 'have-local-offer') throw new Error('remote answer in ' + this.signalingState);
    if (lines(d.sdp).join() !== lines(this.localDescription.sdp).join()) throw Object.assign(new Error(MLINE_ERROR), { name: 'InvalidAccessError' });
    this.remoteDescription = d; this.settle();
  }
  settle() {
    this.signalingState = 'stable'; this.currentLocalDescription = this.localDescription; this.currentRemoteDescription = this.remoteDescription;
    this.tx.forEach(t => { t.currentDirection = t.direction; });
  }
  async addIceCandidate() { }
}

function side(name, { withVideo = true } = {}) {
  const pcs = [], out = [], errors = [];
  const audioEl = { style: {}, play: () => Promise.resolve(), pause() { }, setSinkId: () => Promise.resolve(), srcObject: null };
  const window = { isSecureContext: true, localStorage: { getItem: () => null },
    AudioContext: class { constructor() { this.state = 'running'; } createMediaStreamSource() { return { connect() { }, disconnect() { } }; } createAnalyser() { return { fftSize: 0, getByteTimeDomainData() { } }; } } };
  const document = { querySelectorAll: () => [], getElementById: () => null, createElement: () => audioEl, body: { appendChild() { } }, addEventListener() { } };
  const mic = { kind: 'audio', enabled: true, readyState: 'live', stop() { } };
  const navigator = { mediaDevices: { getUserMedia: async () => ({ getAudioTracks: () => [mic], getTracks: () => [mic] }), enumerateDevices: async () => [] } };
  const ctx = { window, navigator, document, console: { warn() { }, error() { }, debug() { }, log() { }, info() { } },
    MediaStream: class { constructor(t) { this.t = t || []; } getAudioTracks() { return this.t; } getVideoTracks() { return []; } },
    RTCPeerConnection: class extends ChromiumLikePc { constructor() { super(name + pcs.length); pcs.push(this); } },
    RTCSessionDescription: class { constructor(d) { Object.assign(this, d); } }, RTCIceCandidate: class { constructor(c) { Object.assign(this, c); } },
    setTimeout: () => 1, clearTimeout() { }, setInterval: () => 1, clearInterval() { }, requestAnimationFrame: () => 1 };
  vm.createContext(ctx);
  if (withVideo) { vm.runInContext(VIDEO, ctx); window.ipopCallVideo.configure(true); }
  vm.runInContext(AUDIO, ctx);
  const helper = { invokeMethodAsync: (m, ...a) => { if (m === 'OnWebRtcError') errors.push(a[0]); out.push([m, ...a]); return Promise.resolve(); } };
  return { name, audio: window.ipopAudio, video: window.ipopCallVideo, pcs, out, errors, helper, pc: () => pcs[pcs.length - 1] };
}

// One message at a time, in the order each side sent them (the hub keeps the order per connection), alternating sides.
async function deliver(from, to, polite, keep = () => true) {
  const msg = from.out.shift();
  if (!msg) return false;
  const [m, id, payload] = msg;
  if (!keep(msg)) return true;
  if (m === 'OnOfferGenerated') await to.audio.handleSignal(id, 'offer', payload, polite);
  else if (m === 'OnAnswerGenerated') await to.audio.handleSignal(id, 'answer', payload, polite);
  else if (m === 'OnVideoSignal' && to.video) to.video.peerMedia(id, payload);
  await new Promise(r => setImmediate(r));   // the network is slower than the browser: work a signal started is done first
  return true;
}
async function pump(a, b) {
  for (let i = 0; i < 100; i++) {
    const x = await deliver(a, b, true), y = await deliver(b, a, false);
    if (!x && !y) return;
  }
  throw new Error('signals never settled');
}
const agreed = (a, b) => a.pc().signalingState === 'stable' && b.pc().signalingState === 'stable'
  && lines(a.pc().localDescription.sdp).join() === lines(b.pc().localDescription.sdp).join()
  && a.pc().remoteDescription.sdp === b.pc().localDescription.sdp && b.pc().remoteDescription.sdp === a.pc().localDescription.sdp;

test('the fake rejects an audio-only answer to a video offer, as Chromium does', async () => {
  const pc = new ChromiumLikePc('X');
  pc.addTrack(); pc.addTransceiver('video'); pc.addTransceiver('video');
  await pc.setLocalDescription(await pc.createOffer());
  await assert.rejects(pc.setRemoteDescription({ type: 'answer', sdp: 'v=0\r\nm=audio 9 UDP/TLS/RTP/SAVPF 0\r\na=mid:0\r\n' }), /order of m-lines/);
});

test('resent offer answered twice, video on: the second (older) answer is dropped quietly, video still negotiates', async () => {
  const a = side('A'), b = side('B');
  await a.audio.initCall('c1', true, a.helper);
  await b.audio.initCall('c1', false, b.helper);
  assert.equal(await a.audio.resendOffer('c1'), true);   // B's "rejoin" crossed ours: the same offer once more
  // B answers copy 1 (and says "cap"), A adds the video slots and offers again, then B's answer to copy 2 arrives.
  await pump(a, b);
  assert.deepEqual(a.errors.concat(b.errors), [], 'no red "Couldn\'t process the call signal" text');
  assert.equal(agreed(a, b), true);
  assert.deepEqual(lines(a.pc().localDescription.sdp).map(l => l.split(':')[0]), ['audio', 'video', 'video'], 'the video offer went through');
  assert.equal(a.video.state().canVideo, true);
  assert.equal(b.video.state().canVideo, true);
});

test('both sides offered at once, the lower tab resends: one connection, video, no error', async () => {
  const a = side('A'), b = side('B');
  await Promise.all([a.audio.initCall('c1', true, a.helper), b.audio.initCall('c1', true, b.helper)]);
  await a.audio.resendOffer('c1');
  await pump(a, b);
  assert.deepEqual(a.errors.concat(b.errors), []);
  assert.equal(agreed(a, b), true);
  assert.equal(lines(a.pc().localDescription.sdp).length, 3);
});

test('video switched off (kill switch / older iPop): the resent offer settles audio only, no error', async () => {
  const a = side('A', { withVideo: false }), b = side('B', { withVideo: false });
  await a.audio.initCall('c1', true, a.helper); await b.audio.initCall('c1', false, b.helper);
  await a.audio.resendOffer('c1');
  await pump(a, b);
  assert.deepEqual(a.errors.concat(b.errors), []);
  assert.equal(agreed(a, b), true);
  assert.deepEqual(lines(a.pc().localDescription.sdp), ['audio:0']);
  assert.equal(a.out.filter(m => m[0] === 'OnVideoSignal').length + b.out.filter(m => m[0] === 'OnVideoSignal').length, 0);
});

test('offers carry an id and answers name it; only type and sdp ever reach the browser', async () => {
  const a = side('A'), b = side('B');
  await a.audio.initCall('c1', true, a.helper);
  const offer = JSON.parse(a.out.find(m => m[0] === 'OnOfferGenerated')[2]);
  assert.match(offer.n, /^[a-z0-9]+$/);
  await b.audio.initCall('c1', false, b.helper);
  await b.audio.handleSignal('c1', 'offer', JSON.stringify(offer), true);   // the fake throws on any extra field passed to setRemoteDescription
  const answer = JSON.parse(b.out.find(m => m[0] === 'OnAnswerGenerated')[2]);
  assert.equal(answer.re, offer.n);
  assert.deepEqual(b.errors, []);
});

test('an older client: its offer has no id (answer has none either), its answer has no id (m-line count decides)', async () => {
  const a = side('A', { withVideo: false }), b = side('B', { withVideo: false });
  await b.audio.initCall('c1', false, b.helper);
  const old = new ChromiumLikePc('old'); old.addTrack();
  const o = await old.createOffer(); await old.setLocalDescription(o);
  await b.audio.handleSignal('c1', 'offer', JSON.stringify(o), true);
  const answer = JSON.parse(b.out.find(m => m[0] === 'OnAnswerGenerated')[2]);
  assert.equal('re' in answer, false, 'an older client gets exactly what it got before');
  await old.setRemoteDescription({ type: answer.type, sdp: answer.sdp });

  await a.audio.initCall('c1', true, a.helper);
  const mine = JSON.parse(a.out.find(m => m[0] === 'OnOfferGenerated')[2]);
  const peer = new ChromiumLikePc('old2'); peer.addTrack();
  await peer.setRemoteDescription({ type: 'offer', sdp: mine.sdp });   // an older iPop reads type + sdp only
  const plain = await peer.createAnswer(); await peer.setLocalDescription(plain);
  await a.audio.handleSignal('c1', 'answer', JSON.stringify({ type: 'answer', sdp: 'v=0\r\n' }), false);   // wrong m-line count: dropped
  assert.equal(a.pc().signalingState, 'have-local-offer');
  await a.audio.handleSignal('c1', 'answer', JSON.stringify(plain), false);
  assert.equal(a.pc().signalingState, 'stable');
  assert.deepEqual(a.errors.concat(b.errors), []);
});

test('an answer that fails anyway is logged, not shown; a broken offer is still shown', async () => {
  const a = side('A', { withVideo: false });
  await a.audio.initCall('c1', true, a.helper);
  const mine = JSON.parse(a.out.find(m => m[0] === 'OnOfferGenerated')[2]);
  a.pc().setRemoteDescription = async () => { throw new Error('boom'); };
  await a.audio.handleSignal('c1', 'answer', JSON.stringify({ type: 'answer', sdp: mine.sdp, re: mine.n }), false);
  assert.deepEqual(a.errors, []);
  const b = side('B', { withVideo: false });
  await b.audio.initCall('c1', false, b.helper);
  b.pc().setRemoteDescription = async () => { throw new Error('bad offer'); };
  await b.audio.handleSignal('c1', 'offer', JSON.stringify(mine), true);
  assert.equal(b.errors.length, 1);
  assert.match(b.errors[0], /offer/);
});
