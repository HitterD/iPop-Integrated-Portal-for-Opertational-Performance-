// Two offers crossing on a 1:1 call (both sides came back from a reload at once, two ICE restarts): two real copies of
// js/webrtc-audio.js, each in its own vm with a fake RTCPeerConnection that keeps the offer/answer state machine and a
// fresh ICE ufrag per description, wired back to back. Reproduces the "Connecting audio…" hang (both rolled back,
// each dropped the other's answer) and checks the tie-break that .NET passes in (CallState.Glare.cs, polite).
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const AUDIO = fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot/js/webrtc-audio.js'), 'utf8');
const VIDEO = fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot/js/webrtc-video.js'), 'utf8');

class FakePc {
  constructor(name) {
    this.name = name; this.n = 0; this.signalingState = 'stable'; this.connectionState = 'new';
    this.localDescription = null; this.remoteDescription = null; this.currentRemoteDescription = null; this.currentLocalDescription = null;
    this.stable = { local: null, remote: null };
  }
  addTrack() { } addTransceiver() { } close() { this.signalingState = 'closed'; } getSenders() { return []; } getTransceivers() { return []; }
  async createOffer() { return { type: 'offer', sdp: `ufrag:${this.name}${++this.n}` }; }
  async createAnswer() { return { type: 'answer', sdp: `ufrag:${this.name}${++this.n}` }; }
  async setLocalDescription(d) {
    if (d.type === 'rollback') {
      if (this.signalingState !== 'have-local-offer') throw new Error('nothing to roll back');
      this.localDescription = this.stable.local; this.signalingState = 'stable'; return;
    }
    if (d.type === 'offer') { if (this.signalingState !== 'stable') throw new Error('offer in ' + this.signalingState); this.localDescription = d; this.signalingState = 'have-local-offer'; return; }
    if (this.signalingState !== 'have-remote-offer') throw new Error('answer in ' + this.signalingState);
    this.localDescription = d; this.signalingState = 'stable'; this.settle();
  }
  async setRemoteDescription(d) {
    if (d.type === 'offer') { if (this.signalingState !== 'stable') throw new Error('remote offer in ' + this.signalingState); this.remoteDescription = d; this.signalingState = 'have-remote-offer'; return; }
    if (this.signalingState !== 'have-local-offer') throw new Error('remote answer in ' + this.signalingState);
    this.remoteDescription = d; this.signalingState = 'stable'; this.settle();
  }
  settle() {
    this.currentLocalDescription = this.localDescription; this.currentRemoteDescription = this.remoteDescription;
    this.stable = { local: this.localDescription, remote: this.remoteDescription };
  }
  async addIceCandidate(c) { (this.cands = this.cands || []).push(c.candidate); }
}

// One side: a real webrtc-audio.js; video = the real webrtc-video.js (switched on) or nothing (an older iPop / kill switch).
function side(name, { withVideo = false } = {}) {
  const pcs = [];
  const out = [];
  const audioEl = { style: {}, play: () => Promise.resolve(), pause() { }, setSinkId: () => Promise.resolve(), srcObject: null };
  const window = { isSecureContext: true, localStorage: { getItem: () => null },
    AudioContext: class { constructor() { this.state = 'running'; } createMediaStreamSource() { return { connect() { }, disconnect() { } }; } createAnalyser() { return { fftSize: 0, getByteTimeDomainData() { } }; } } };
  const document = { querySelectorAll: () => [], getElementById: () => null, createElement: () => audioEl, body: { appendChild() { } }, addEventListener() { } };
  const mic = { kind: 'audio', enabled: true, readyState: 'live', stop() { } };
  const navigator = { mediaDevices: { getUserMedia: async () => ({ getAudioTracks: () => [mic], getTracks: () => [mic] }), enumerateDevices: async () => [] } };
  const ctx = { window, navigator, document, console: { warn() { }, error() { }, debug() { }, log() { }, info() { } },
    MediaStream: class { constructor(t) { this.t = t || []; } getAudioTracks() { return this.t; } getVideoTracks() { return []; } },
    RTCPeerConnection: class extends FakePc { constructor() { super(name + pcs.length); pcs.push(this); } },
    RTCSessionDescription: class { constructor(d) { Object.assign(this, d); } }, RTCIceCandidate: class { constructor(c) { Object.assign(this, c); } },
    setTimeout: () => 1, clearTimeout() { }, setInterval: () => 1, clearInterval() { }, requestAnimationFrame: () => 1 };
  vm.createContext(ctx);
  if (withVideo) { vm.runInContext(VIDEO, ctx); window.ipopCallVideo.configure(true); }
  vm.runInContext(AUDIO, ctx);
  const helper = { invokeMethodAsync: (m, ...a) => { out.push([m, ...a]); return Promise.resolve(); } };
  return { name, audio: window.ipopAudio, video: window.ipopCallVideo, pcs, out, helper, pc: () => pcs[pcs.length - 1] };
}

const KIND = { OnOfferGenerated: 'offer', OnAnswerGenerated: 'answer' };
// Delivers what each side sent to the other until nothing is left. Both outboxes are taken first, so two offers
// written at the same moment really cross (each arrives while the receiver's own offer is pending).
async function pump(a, b, politeA, politeB) {
  for (let round = 0; round < 10; round++) {
    const fromA = a.out.splice(0), fromB = b.out.splice(0);
    const todo = [];
    for (const [m, id, payload] of fromA) if (KIND[m]) todo.push(b.audio.handleSignal(id, KIND[m], payload, politeB));
    for (const [m, id, payload] of fromB) if (KIND[m]) todo.push(a.audio.handleSignal(id, KIND[m], payload, politeA));
    if (!todo.length) return;
    await Promise.all(todo);
  }
  throw new Error('signals never settled');
}

// What ICE needs: each side's remote description is exactly what the other side has as its local one, both stable.
const agreed = (a, b) => a.pc().signalingState === 'stable' && b.pc().signalingState === 'stable'
  && a.pc().remoteDescription?.sdp === b.pc().localDescription?.sdp && b.pc().remoteDescription?.sdp === a.pc().localDescription?.sdp;

async function bothOfferAtOnce(opts) {
  const a = side('A', opts), b = side('B', opts);
  await Promise.all([a.audio.initCall('c1', true, a.helper), b.audio.initCall('c1', true, b.helper)]);
  return { a, b };
}

test('reproduction: both offer at once and both roll back (old rule, no tie-break) -> descriptions never agree', async () => {
  const { a, b } = await bothOfferAtOnce();
  await pump(a, b, undefined, undefined);
  assert.equal(agreed(a, b), false, 'each answered the other and dropped the answer it got: the "Connecting audio…" hang');
});

test('tie-break: the lower tab keeps its offer (polite=false), the other rolls back and answers -> one agreed connection', async () => {
  const { a, b } = await bothOfferAtOnce();
  await pump(a, b, false, true);
  assert.equal(agreed(a, b), true);
  assert.equal(a.pc().localDescription.type, 'offer', 'A kept its own offer');
  assert.equal(b.pc().localDescription.type, 'answer', 'B answered it');
  assert.equal(b.pcs.length, 2, 'B answered on a fresh connection (no rollback of a first offer)');
  assert.equal(b.pcs[0].signalingState, 'closed');
  assert.equal(a.pcs.length, 1);
  assert.equal(a.out.length + b.out.length, 0);
});

test('only one side knows the tie-break (the other side is an older iPop that always rolls back): still agreed', async () => {
  const { a, b } = await bothOfferAtOnce();
  await pump(a, b, false, undefined);   // B = older client: rolls back, like before
  assert.equal(agreed(a, b), true);
});

test('a single offer (one side reloaded) is answered whatever polite says', async () => {
  for (const polite of [false, true, undefined]) {
    const a = side('A'), b = side('B');
    await a.audio.initCall('c1', true, a.helper);
    await b.audio.initCall('c1', false, b.helper);
    await pump(a, b, !polite, polite);
    assert.equal(agreed(a, b), true, 'polite=' + polite);
  }
});

test('ICE restarts crossing on a connected call: settles on one, the roles of the connection stay as they were', async () => {
  const a = side('A', { withVideo: true }), b = side('B', { withVideo: true });
  await a.audio.initCall('c1', true, a.helper); await b.audio.initCall('c1', false, b.helper);
  await pump(a, b, false, true);
  // both restart at once: each makes a new offer on the connected connection
  for (const s of [a, b]) { s.pc().connectionState = 'failed'; s.pc().onconnectionstatechange(); }
  await new Promise(r => setImmediate(r));
  await pump(a, b, false, true);
  assert.equal(agreed(a, b), true);
  assert.deepEqual([a.out.length, b.out.length], [0, 0]);
});

test('video: after the crossing, the side that answered says "cap" and the other adds the video slots (a fresh callee connection)', async () => {
  const { a, b } = await bothOfferAtOnce({ withVideo: true });
  // count "cap" as it is sent (pump() only carries SDP)
  const caps = { A: 0, B: 0 };
  const origA = a.helper.invokeMethodAsync, origB = b.helper.invokeMethodAsync;
  a.helper.invokeMethodAsync = (m, ...x) => { if (m === 'OnVideoSignal' && x[1] === '{"cap":true}') caps.A++; return origA(m, ...x); };
  b.helper.invokeMethodAsync = (m, ...x) => { if (m === 'OnVideoSignal' && x[1] === '{"cap":true}') caps.B++; return origB(m, ...x); };
  await pump(a, b, false, true);
  assert.equal(agreed(a, b), true);
  assert.deepEqual(caps, { A: 0, B: 1 }, 'B (rolled back, answered) is the answerer now; A stays the offerer');
});

test('video switched off (or an older iPop): the crossing settles the same and nothing about video is sent', async () => {
  const { a, b } = await bothOfferAtOnce();
  const sent = [];
  for (const s of [a, b]) { const o = s.helper.invokeMethodAsync; s.helper.invokeMethodAsync = (m, ...x) => { sent.push(m); return o(m, ...x); }; }
  await pump(a, b, false, true);
  assert.equal(agreed(a, b), true);
  assert.equal(sent.filter(m => m === 'OnVideoSignal').length, 0);
});

test('the peer missed our offer (it was still loading): resendOffer sends the same one again and it connects', async () => {
  const { a, b } = await bothOfferAtOnce();
  a.out.splice(0);   // A's offer reached B before B was in the call: dropped
  await pump(a, b, false, true);   // B's offer reaches A: A (lower tab) keeps its own and ignores it
  assert.equal(agreed(a, b), false);
  const first = a.pc().localDescription.sdp;
  assert.equal(await a.audio.resendOffer('c1'), true, 'B\'s "rejoin" made A send its pending offer again');
  await pump(a, b, false, true);
  assert.equal(agreed(a, b), true);
  assert.equal(a.pc().localDescription.sdp, first, 'the same offer on the same connection, no new one');
  assert.equal(a.pcs.length, 1);
});

test('resendOffer does nothing once the offer was answered, or for another call', async () => {
  const a = side('A'), b = side('B');
  await a.audio.initCall('c1', true, a.helper); await b.audio.initCall('c1', false, b.helper);
  await pump(a, b, false, true);
  assert.equal(await a.audio.resendOffer('c1'), false);
  assert.equal(await a.audio.resendOffer('other'), false);
  assert.equal(a.out.length, 0);
});

test('candidates that came before the crossing offer are kept for the fresh connection', async () => {
  const { a, b } = await bothOfferAtOnce();
  await b.audio.handleSignal('c1', 'candidate', JSON.stringify({ candidate: 'cand-from-A' }), true);   // queued: no remote description yet
  await pump(a, b, false, true);
  assert.equal(agreed(a, b), true);
  assert.deepEqual(b.pc().cands, ['cand-from-A']);
});
