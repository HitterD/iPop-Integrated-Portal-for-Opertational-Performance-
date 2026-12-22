// js/webrtc-quality.js (adaptive 1:1 video), the share tie-break and keyboard zoom of webrtc-share.js / webrtc-video.js,
// and meeting-float.js lending its floating window to a minimized 1:1 call (setTrackSource).
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const js = f => path.join(__dirname, '../src/IPop.Web/wwwroot/js', f);
const q = require(js('webrtc-quality.js'));
const share = require(js('webrtc-share.js'));
const video = require(js('webrtc-video.js'));

const L = q.LADDER.map(p => [p.name, p.height, p.fps, p.maxBitrate]);
const WIFI = { metered: false, warm: false }, CELL = { metered: true, warm: false };
/// Runs samples through the ladder; returns every state.
function run(st, samples, opts = WIFI) { const out = []; for (const s of samples) { st = q.ladderNext(st, s, opts); out.push(st); } return out; }
const times = (n, s) => Array.from({ length: n }, () => s);

test('ladder: L0 720p30 2.5 Mbps, L1 540p24 1.2 Mbps, L2 360p20 600 kbps, L3 270p15 300 kbps; face beside a share 270p15 250 kbps', () => {
  assert.deepEqual(L, [['L0', 720, 30, 2500000], ['L1', 540, 24, 1200000], ['L2', 360, 20, 600000], ['L3', 270, 15, 300000]]);
  const pick = o => { const p = q.cameraProfile(o); return [p.height, p.fps, p.maxBitrate]; };
  assert.deepEqual(pick({ sharing: false, level: 0 }), [720, 30, 2500000]);
  assert.deepEqual(pick({ sharing: false, level: 9 }), [270, 15, 300000], 'never below L3 (L4 = the voice-driven pause)');
  assert.deepEqual(pick({ sharing: true, level: 0 }), [270, 15, 250000]);
});

test('start: Wi-Fi at L0, mobile data at L2 and never above L1', () => {
  assert.equal(q.ladderStart(false).level, 0);
  assert.equal(q.ladderStart(true).level, 2);
  const wide = { aob: 50e6, loss: 0, rtt: 0.02 };
  const st = run(q.ladderStart(true), times(40, wide), CELL);
  assert.equal(st[st.length - 1].level, 1, 'a wide link on mobile data climbs to L1 only');
  assert.equal(Math.min(...st.map(x => x.level)), 1);
  assert.equal(q.ladderMetered({ ...q.ladderStart(false), level: 0 }, true).level, 2, 'onto mobile data mid-call: L2');
  assert.equal(q.ladderMetered({ ...q.ladderStart(false), level: 3 }, true).level, 3);
  assert.equal(q.ladderMetered({ ...q.ladderStart(true), level: 2 }, false).level, 0, 'back on Wi-Fi: L0');
});

test('warm-up: the ramp-up estimate is ignored, but loss / round trip still step down', () => {
  const ramp = { aob: 300000, loss: 0, rtt: 0.02 };
  const st = run(q.ladderStart(false), times(6, ramp), { metered: false, warm: true });
  assert.deepEqual(st.map(x => x.level), [0, 0, 0, 0, 0, 0], '30 s of a low estimate during ramp-up: stays at 720p');
  const lossy = run(q.ladderStart(false), times(2, { aob: 300000, loss: 0.08, rtt: 0.05 }), { metered: false, warm: true });
  assert.equal(lossy[1].level, 1, 'loss > 5% for two samples during warm-up: one step down');
  const slow = run(q.ladderStart(false), times(2, { aob: null, loss: 0, rtt: 0.45 }), { metered: false, warm: true });
  assert.equal(slow[1].level, 1, 'round trip > 400 ms during warm-up: one step down');
  assert.equal(run(q.ladderStart(false), [{ loss: 0.08 }, { loss: 0 }], { metered: false, warm: true })[1].level, 0, 'one bad sample is not enough');
});

test('after warm-up: an estimate under 0.9x the cap, or FALLEN to 80% of its best under 1.2x the cap, for two samples steps down, straight to the step it fits', () => {
  const at = aob => ({ aob, loss: 0, rtt: 0.02 });
  assert.equal(run(q.ladderStart(false), [at(5500000), at(2800000), at(2800000)])[2].level, 1, 'fell from 5.5 to 2.8 Mbps (< 1.2 x 2.5 Mbps)');
  assert.ok(run(q.ladderStart(false), times(10, at(2800000))).every(x => x.level === 0), 'a held 2.8 Mbps (1.12x) is not congestion');
  assert.equal(run(q.ladderStart(false), [at(3000000), at(2700000), at(2700000)])[2].level, 0, '2.7 of a best 3.0 Mbps (90%) is noise, not a fall');
  assert.ok(run(q.ladderStart(false), times(10, at(2400000))).every(x => x.level === 0), '0.96x the cap: the encoder still gets ~the cap');
  assert.equal(run(q.ladderStart(false), times(2, at(2200000)))[1].level, 1, 'under 0.9x the cap: down');
  assert.equal(run(q.ladderStart(false), times(2, at(800000)))[1].level, 2, '800 kbps fits L2 (720 kbps)');
  assert.equal(run(q.ladderStart(false), times(2, at(100000)))[1].level, 3);
  assert.equal(run(q.ladderStart(false), [at(5500000), at(3100000), at(3100000)])[2].level, 0, '3.1 Mbps is enough for L0');
});

test('measured case: L1 entered with the estimate held at 1.22x its cap (from the L2 probe) stays at L1', () => {
  const st = run({ ...q.ladderStart(false), level: 1 }, times(3, { aob: 1462000, loss: 0, rtt: 0.001 }));
  assert.ok(st.every(x => x.level === 1));
});

test('qualityLimitationReason "bandwidth" (every Chrome ramp-up) is NOT a reason to step down: never locked at 300 kbps', () => {
  const stats = [
    { type: 'outbound-rtp', kind: 'video', qualityLimitationReason: 'bandwidth', packetsSent: 1000 },
    { type: 'candidate-pair', nominated: true, state: 'succeeded', availableOutgoingBitrate: 5500000, currentRoundTripTime: 0.002 },
  ];
  let st = q.ladderStart(false), prev = null;
  for (let i = 0; i < 24; i++) {   // two minutes: warm-up, then plenty of room
    stats[0].packetsSent += 500;
    const s = q.linkSample(stats, prev); prev = s.counters;
    st = q.ladderNext(st, s, { metered: false, warm: i < 6 });
  }
  assert.equal(st.level, 0);
});

test('climbs back: three samples over 1.5x the cap of the step above = one step up, L3 -> L0 in under a minute', () => {
  const wide = { aob: 5500000, loss: 0, rtt: 0.02 };
  const st = run({ ...q.ladderStart(false), level: 3 }, times(12, wide));
  const firstAt = lvl => st.findIndex(x => x.level === lvl) + 1;
  assert.equal(firstAt(2), 3);
  assert.equal(firstAt(1), 6);
  assert.equal(firstAt(0), 9, '9 samples = 45 s');
  assert.equal(st[11].level, 0);
});

test('the cap holds the estimate down (aob ~ 2x my cap): clean samples still try one step up and it sticks', () => {
  // Chrome may keep availableOutgoingBitrate near what the cap lets through: never 1.5x the next step's cap.
  let st = { ...q.ladderStart(false), level: 3 }, t = 0;
  const seen = [];
  while (st.level > 0 && t < 60) { st = q.ladderNext(st, { aob: 2.5 * q.LADDER[st.level].maxBitrate, loss: 0, rtt: 0.02 }, WIFI); seen.push(st.level); t++; }
  assert.equal(st.level, 0, 'back at 720p');
  assert.ok(t * 5 <= 120, `took ${t * 5} s`);
});

test('a try that fails falls back, and the next try waits twice as long (link really narrow)', () => {
  const narrowAt = 800000;   // fits L2, not L1 (1.44 Mbps)
  let st = { ...q.ladderStart(false), level: 2 };
  const levels = [];
  for (let i = 0; i < 60; i++) { st = q.ladderNext(st, { aob: Math.min(narrowAt, 2.5 * q.LADDER[st.level].maxBitrate), loss: 0, rtt: 0.02 }, WIFI); levels.push(st.level); }
  const ups = levels.map((l, i) => (i && l < levels[i - 1] ? i : -1)).filter(i => i >= 0);
  assert.ok(ups.length >= 2 && ups.length <= 4, `tries: ${ups}`);
  assert.ok(ups[1] - ups[0] > ups[0] + 1, 'the second try waits longer than the first');
  assert.ok(levels.filter(l => l === 2).length > levels.length * 0.7, 'most of the time at the step that fits');
  assert.ok(levels.every(l => l >= 1));
});

test('network trouble: loss > 5% or round trip > 400 ms steps down one step per two samples, then recovers', () => {
  const bad = { aob: 5500000, loss: 0.1, rtt: 0.05 };
  const st = run(q.ladderStart(false), times(8, bad));
  assert.deepEqual(st.map(x => x.level), [0, 1, 1, 2, 2, 3, 3, 3]);
  const back = run(st[7], times(20, { aob: 5500000, loss: 0, rtt: 0.02 }));
  assert.equal(back[back.length - 1].level, 0);
  assert.equal(run(q.ladderStart(false), times(2, { aob: 5500000, loss: 0.05, rtt: 0.4 }))[1].level, 0, 'exactly 5% / 400 ms is still fine');
});

test('no availableOutgoingBitrate (Firefox / Safari): never steps down without loss / round trip evidence', () => {
  const quiet = { aob: null, loss: 0.01, rtt: 0.05 };
  assert.ok(run(q.ladderStart(false), times(40, quiet)).every(x => x.level === 0));
  const st = run(q.ladderStart(false), times(2, { aob: null, loss: 0.2, rtt: 0.05 }));
  assert.equal(st[1].level, 1);
  const back = run(st[1], times(12, quiet));
  assert.equal(back[back.length - 1].level, 0, 'climbs back by trying once the loss is gone');
});

test('linkSample: selected pair estimate + round trip; video loss = (lost + retransmitted) / sent since the last sample', () => {
  const stats = [
    { type: 'transport', selectedCandidatePairId: 'p2' },
    { type: 'candidate-pair', id: 'p1', nominated: true, state: 'succeeded', availableOutgoingBitrate: 1, currentRoundTripTime: 0.9 },
    { type: 'candidate-pair', id: 'p2', nominated: true, state: 'succeeded', availableOutgoingBitrate: 3000000, currentRoundTripTime: 0.05 },
    { type: 'outbound-rtp', kind: 'video', packetsSent: 1000, retransmittedPacketsSent: 5 },
    { type: 'outbound-rtp', kind: 'audio', packetsSent: 9999 },
    { type: 'remote-inbound-rtp', kind: 'video', packetsLost: 10, fractionLost: 0.25, roundTripTime: 0.06 },
  ];
  const a = q.linkSample(stats, null);
  assert.deepEqual([a.aob, a.rtt, a.loss], [3000000, 0.05, null], 'the first sample has no loss yet');
  stats[3].packetsSent = 1200; stats[3].retransmittedPacketsSent = 15; stats[5].packetsLost = 20;
  assert.equal(q.linkSample(stats, a.counters).loss, 0.1, '(10 lost + 10 retransmitted) / 200 sent; not the noisy 25% fractionLost');
  delete stats[3].retransmittedPacketsSent;
  assert.equal(q.linkSample(stats, { sent: 1000, lost: 10 }).loss, 0.05, 'no retransmission count: lost / sent');
  const ff = q.linkSample([{ type: 'candidate-pair', selected: true, currentRoundTripTime: 0.1 }, { type: 'remote-inbound-rtp', kind: 'video', roundTripTime: 0.2, fractionLost: 0.07 }], { sent: 0, lost: 0 });
  assert.deepEqual([ff.aob, ff.rtt, ff.loss], [null, 0.1, 0.07], 'no counters: the pair round trip, fractionLost');
  const both = [
    { type: 'media-source', id: 'm1', kind: 'video', trackIdentifier: 'cam' }, { type: 'media-source', id: 'm2', kind: 'video', trackIdentifier: 'scr' },
    { type: 'outbound-rtp', id: 'o1', kind: 'video', mediaSourceId: 'm1', packetsSent: 1100 }, { type: 'outbound-rtp', id: 'o2', kind: 'video', mediaSourceId: 'm2', packetsSent: 5000 },
    { type: 'remote-inbound-rtp', kind: 'video', localId: 'o1', packetsLost: 5 }, { type: 'remote-inbound-rtp', kind: 'video', localId: 'o2', packetsLost: 900 },
  ];
  assert.equal(q.linkSample(both, { sent: 1000, lost: 0, retx: 0 }, 'cam').loss, 0.05, 'a shared screen\'s loss does not move the camera');
  assert.equal(q.linkSample(both, null, 'cam').counters.sent, 1100);
  assert.equal(q.linkSample(both, null, 'gone').counters.sent, 6100, 'track not found (no media-source stats): every video stream');
  const rtcp = q.linkSample([{ type: 'remote-inbound-rtp', kind: 'video', roundTripTime: 0.2 }], null);
  assert.equal(rtcp.rtt, 0.2, 'no pair round trip: the video RTCP round trip');
});

test('metered: mobile data or Data Saver; the Android app\'s own answer wins when it has one', () => {
  assert.equal(q.metered({ connection: { type: 'cellular' } }), true);
  assert.equal(q.metered({ connection: { type: 'wifi', saveData: true } }), true);
  assert.equal(q.metered({ connection: { type: 'wifi' } }), false);
  assert.equal(q.metered({}), false, 'Safari / Firefox: no Network Information API = not metered');
  assert.equal(q.metered({ connection: { type: 'wifi' } }, { isMetered: () => true }), true);
  assert.equal(q.metered({ connection: { type: 'cellular' } }, { isMetered: () => false }), false);
  assert.equal(q.metered({ connection: { type: 'cellular' } }, { isMetered: () => { throw new Error('old app'); } }), true);
});

test('camera sender parameters: scaled by the short side of the track, balanced, paused = encoding off', () => {
  const p = q.cameraParams({ transactionId: 't', encodings: [{ active: true }] }, q.LADDER[2], { width: 1280, height: 720 }, false);
  assert.equal(p.transactionId, 't');
  assert.equal(p.degradationPreference, 'balanced');
  assert.deepEqual(p.encodings, [{ active: true, maxBitrate: 600000, maxFramerate: 20, scaleResolutionDownBy: 2 }]);
  assert.equal(q.cameraParams({}, q.LADDER[0], { width: 640, height: 480 }, false).encodings[0].scaleResolutionDownBy, 1, 'never scale up');
  assert.equal(q.cameraParams({}, q.LADDER[0], { width: 1280, height: 720 }, true).encodings[0].active, false);
  assert.equal(q.cameraParams({}, q.LADDER[0], {}, false).encodings[0].scaleResolutionDownBy, 1, 'no settings: assume 720');
});

test('portrait phone camera: 720x1280 is scaled by its width (short side), not its height', () => {
  const scale = (lvl, w, h) => q.cameraParams({}, q.LADDER[lvl], { width: w, height: h }, false).encodings[0].scaleResolutionDownBy;
  assert.equal(scale(0, 720, 1280), 1, 'L0 sends 720x1280, not 405x720');
  assert.equal(scale(2, 720, 1280), 2, 'L2 sends 360x640');
  assert.equal(scale(2, 1280, 720), scale(2, 720, 1280), 'same as landscape');
  assert.equal(q.cameraParams({}, q.SHARE_FACE, { width: 1080, height: 1920 }, false).encodings[0].scaleResolutionDownBy, 4);
});

test('screen keeps its resolution; mobile data lowers its bitrate to 1.2 Mbps', () => {
  assert.equal(q.screenBitrateFor(false), 2500000);
  assert.equal(q.screenBitrateFor(true), 1200000);
  const t = share.tuneParams({ encodings: [{}] }, q.screenBitrateFor(true));
  assert.equal(t.encodings[0].maxBitrate, 1200000);
  assert.equal(t.degradationPreference, 'maintain-resolution');
});

test('share tie-break: both press Share at once -> exactly one keeps sharing (the side that wins ties)', () => {
  // A wins ties, B does not; both are sharing and see the other's screen:true within the race window.
  const aStops = video.shareYields(false, true, true, true, true);
  const bStops = video.shareYields(false, true, true, true, false);
  assert.equal(aStops, false);
  assert.equal(bStops, true);
  // Not a race (they started well after me): the last one to start wins, whatever the rank.
  assert.equal(video.shareYields(false, true, true, false, true), true);
});

test('keyboard zoom / move on a shared screen: + - 0 and arrows, always inside the picture', () => {
  const fit = { scale: 1, x: 0, y: 0 };
  const z = share.keyView(fit, '+', 400, 200);
  assert.equal(z.scale, 1.25);
  assert.deepEqual(share.keyView(z, '0', 400, 200), fit);
  assert.equal(share.keyView(fit, '-', 400, 200).scale, 1, 'never below fit');
  const moved = share.keyView({ scale: 2, x: -200, y: -100 }, 'ArrowLeft', 400, 200);
  assert.deepEqual(moved, { scale: 2, x: -160, y: -100 });
  assert.equal(share.keyView(fit, 'ArrowRight', 400, 200).x, 0, 'nothing to move at fit');
  assert.equal(share.keyView(fit, 'a', 400, 200), null);
});

test('meeting-float.js: setTrackSource lends the window to a 1:1 call and gives it back to Meeting Rooms', () => {
  const attached = [];
  const vid = () => ({ readyState: 4, srcObject: null, classList: { add() { }, remove() { } }, addEventListener() { } });
  const vids = [vid(), vid()];
  const el = { querySelectorAll: () => vids, querySelector: () => null, addEventListener() { }, toggleAttribute() { }, classList: { toggle() { } },
    dataset: {}, style: {}, offsetWidth: 320, offsetHeight: 200 };
  const window = { matchMedia: () => ({ matches: true }),
    ipopRooms: { floatTrack: (id, src) => ({ who: 'room', attach: e => attached.push(['room', id, src]), detach() { } }) } };
  const ctx = { window, document: { createElement: () => ({ setAttribute() { }, getBoundingClientRect: () => ({ width: 0 }), remove() { } }), body: { appendChild() { } },
    documentElement: { clientWidth: 1200 }, querySelector: () => null }, localStorage: { getItem: () => null, setItem() { } }, getComputedStyle: () => ({ getPropertyValue: () => '16' }),
    addEventListener() { }, removeEventListener() { }, requestAnimationFrame() { }, setTimeout, innerWidth: 1200, innerHeight: 800, screen: {}, console };
  vm.runInNewContext(fs.readFileSync(js('meeting-float.js'), 'utf8'), ctx);
  const f = window.ipopMeetingFloat;
  f.attach(el, false);
  const call = { attach: e => attached.push(['call']), detach() { } };
  assert.equal(f.setTrackSource((id, src) => (src === 'screen' ? call : null)), null);
  f.show('peer', 'screen', false);
  assert.deepEqual(attached.pop(), ['call']);
  f.setTrackSource(null);   // back to Meeting Rooms
  f.detach(); f.attach(el, false);
  f.show('p1', 'camera', false);
  assert.deepEqual(attached.pop(), ['room', 'p1', 'camera']);
});

test('webrtc-video.js floatTrack: one adapter per stream (the window compares tracks), muted, null when off', () => {
  const window = { localStorage: { getItem: () => '1' } };
  const ctx = { window, navigator: {}, document: { querySelectorAll: () => [] }, console, MediaStream: class { } };
  vm.runInNewContext(fs.readFileSync(js('webrtc-video.js'), 'utf8'), ctx);
  const v = window.ipopCallVideo;
  assert.equal(v.floatTrack('camera'), null);
  assert.equal(v.floatTrack('screen'), null);
  const meetingSource = () => 'meeting';
  let lent = meetingSource;
  window.ipopMeetingFloat = { setTrackSource: fn => { const prev = lent; lent = fn; return prev; }, refresh() { } };
  v.useFloat(true);
  assert.equal(typeof lent, 'function');
  assert.notEqual(lent, meetingSource);
  v.useFloat(false);
  assert.equal(lent, meetingSource, 'the source from before is given back, not null');
});

function qualityBrowser(enabled) {
  const timers = [], cleared = [], listeners = [];
  let statsCalls = 0;
  const pc = { getStats: async () => { statsCalls++; return new Map(); } };
  const window = { ipopCallVideo: { state: () => ({ enabled: enabled.value }), peerConnection: () => pc, senders: () => ({}), refresh() { } } };
  const navigator = { connection: { type: 'cellular', addEventListener: (t, f) => listeners.push(t), removeEventListener() { } } };
  vm.runInNewContext(fs.readFileSync(js('webrtc-quality.js'), 'utf8'), {
    window, navigator, console,
    setInterval: (f, ms) => { timers.push(ms); return timers.length; }, clearInterval: id => cleared.push(id),
  });
  return { q: window.ipopCallQuality, timers, cleared, listeners, stats: () => statsCalls };
}

test('flag OFF: loading the script and every hook is a no-op (no timer, no getStats, no network listener, no Low data)', async () => {
  const enabled = { value: false };
  const b = qualityBrowser(enabled);
  assert.deepEqual(b.timers, [], 'nothing runs at load');
  b.q.start();
  assert.deepEqual(b.timers, []);
  assert.deepEqual(b.listeners, []);
  assert.equal(b.q.active(), false);
  await b.q.sample();
  b.q.recheck();
  assert.equal(b.stats(), 0);
  assert.deepEqual(JSON.parse(JSON.stringify(b.q.flags())), { lowData: false, videoPaused: false }, 'even on mobile data');
});

test('flag ON: a call starts the 5 s sampling and the network listener; the end of the call stops them', async () => {
  const enabled = { value: true };
  const b = qualityBrowser(enabled);
  assert.deepEqual(b.timers, [], 'still nothing at load: webrtc-video.js starts it per call');
  b.q.start();
  assert.deepEqual(b.timers, [5000]);
  assert.deepEqual(b.listeners, ['change']);
  assert.equal(b.q.flags().lowData, true);
  await b.q.sample();
  assert.equal(b.stats(), 1);
  b.q.stop();
  assert.equal(b.q.active(), false);
  assert.equal(b.cleared.length, 1);
  assert.equal(b.q.flags().lowData, false);
});

test('in the browser: Chrome ramp-up ("bandwidth", low estimate) for 30 s keeps 720p / 2.5 Mbps, then a narrow link steps down and a wide one climbs back', async () => {
  let now = 0, aob = 400000;
  const set = [];
  const camera = { getParameters: () => ({ encodings: [{}] }), setParameters: async p => { set.push(p.encodings[0]); } };
  const cameraTrack = { readyState: 'live', getSettings: () => ({ width: 1280, height: 720 }) };
  let sent = 0;
  const pc = { getStats: async () => { sent += 400; return new Map([
    ['o', { type: 'outbound-rtp', kind: 'video', packetsSent: sent, qualityLimitationReason: 'bandwidth' }],
    ['r', { type: 'remote-inbound-rtp', kind: 'video', packetsLost: 0 }],
    ['p', { type: 'candidate-pair', nominated: true, state: 'succeeded', availableOutgoingBitrate: aob, currentRoundTripTime: 0.01 }]]); } };
  const window = { ipopCallVideo: { state: () => ({ enabled: true }), peerConnection: () => pc, senders: () => ({ camera, cameraTrack, sharing: false }) } };
  vm.runInNewContext(fs.readFileSync(js('webrtc-quality.js'), 'utf8'), {
    window, navigator: {}, console, setInterval: () => 1, clearInterval() { }, Date: { now: () => now },
  });
  const Q = window.ipopCallQuality;
  Q.start();
  const tick = async () => { await Q.sample(); await Q.apply(); now += 5000; };
  for (let i = 0; i < 7; i++) await tick();   // 0..30 s: ramp-up
  assert.equal(Q.level(), 0, 'warm-up: still L0');
  assert.equal(set[set.length - 1].maxBitrate, 2500000);
  await tick(); await tick();   // past 30 s with a 400 kbps estimate: fits L3 (360 kbps)
  assert.equal(Q.level(), 3);
  assert.deepEqual([set[set.length - 1].maxBitrate, set[set.length - 1].scaleResolutionDownBy], [300000, 2.67]);
  aob = 6000000;
  for (let i = 0; i < 12; i++) await tick();
  assert.equal(Q.level(), 0, 'climbed back to 720p');
  assert.deepEqual([set[set.length - 1].maxBitrate, set[set.length - 1].scaleResolutionDownBy], [2500000, 1]);
  Q.stop();
});

test('in the browser: a poor voice pauses my camera (L4) and it comes back at L3, then climbs', async () => {
  let now = 0, audioLost = 0, audioRecv = 0, poorVoice = true;
  const set = [];
  const camera = { getParameters: () => ({ encodings: [{}] }), setParameters: async p => { set.push(p.encodings[0]); } };
  const cameraTrack = { readyState: 'live', getSettings: () => ({ width: 1280, height: 720 }) };
  let sent = 0;
  const pc = { getStats: async () => { sent += 400; audioRecv += 250; audioLost += poorVoice ? 50 : 0; return new Map([
    ['o', { type: 'outbound-rtp', kind: 'video', packetsSent: sent }],
    ['r', { type: 'remote-inbound-rtp', kind: 'video', packetsLost: 0 }],
    ['a', { type: 'inbound-rtp', kind: 'audio', packetsLost: audioLost, packetsReceived: audioRecv, jitter: 0.01 }],
    ['p', { type: 'candidate-pair', nominated: true, state: 'succeeded', availableOutgoingBitrate: 6000000, currentRoundTripTime: 0.01 }]]); } };
  const window = { ipopCallVideo: { state: () => ({ enabled: true }), peerConnection: () => pc, senders: () => ({ camera, cameraTrack, sharing: false }) },
    ipopAudio: { classifyQuality: loss => (loss > 0.08 ? 'poor' : 'good') } };
  vm.runInNewContext(fs.readFileSync(js('webrtc-quality.js'), 'utf8'), {
    window, navigator: {}, console, setInterval: () => 1, clearInterval() { }, Date: { now: () => now },
  });
  const Q = window.ipopCallQuality;
  Q.start();
  const tick = async () => { await Q.sample(); await Q.apply(); now += 5000; };
  for (let i = 0; i < 3; i++) await tick();
  assert.equal(Q.flags().videoPaused, true);
  assert.equal(set[set.length - 1].active, false);
  poorVoice = false;
  for (let i = 0; i < 3; i++) await tick();
  assert.equal(Q.flags().videoPaused, false);
  assert.equal(Q.level(), 3, 'back at L3');
  assert.deepEqual([set[set.length - 1].active, set[set.length - 1].maxBitrate], [true, 300000]);
  for (let i = 0; i < 20; i++) await tick();
  assert.equal(Q.level(), 0, 'climbed back to 720p once the warm-up is over');
  Q.stop();
});

test('a noisy or held estimate near the L0 cap does not make the ladder flicker 720p <-> 540p (30 min)', () => {
  let seed = 42; const rnd = () => (seed = (seed * 1103515245 + 12345) & 0x7fffffff) / 0x7fffffff;
  const switches = (start, aobAt) => {
    let st = start, n = 0;
    for (let i = 0; i < 360; i++) { const was = st.level; st = q.ladderNext(st, { aob: aobAt(st), loss: 0, rtt: 0.02 }, WIFI); if (st.level !== was) n++; }
    return { n, level: st.level };
  };
  const held = switches(q.ladderStart(false), () => 2400000 + rnd() * 100000);   // held 2.4-2.5 Mbps
  assert.equal(held.n, 0, `held 2.4-2.5 Mbps: ${held.n} switches`);
  const noisy = switches(q.ladderStart(false), () => 2700000 * (0.9 + rnd() * 0.2));   // 2.7 Mbps +-10%
  assert.equal(noisy.n, 0, `2.7 Mbps +-10%: ${noisy.n} switches`);
  assert.equal(noisy.level, 0);
  const wild = switches(q.ladderStart(false), () => 2700000 * (0.8 + rnd() * 0.4));   // +-20%: the backoff holds
  assert.ok(wild.n <= 16, `2.7 Mbps +-20%: ${wild.n} switches`);
  // L0 really does not fit (2.1 Mbps once there): the tries thin out to one per 4 min, not one per 15 s.
  const fromL1 = switches({ ...q.ladderStart(false), level: 1 }, st => (st.level === 0 ? 2100000 : 2450000));
  assert.ok(fromL1.n <= 20, `held 2.45 Mbps at L1, 2.1 Mbps at L0: ${fromL1.n} switches`);
});

test('after failed tries on a narrow link, the link coming back still climbs L3 -> L0 quickly (a try that finds room resets the wait)', () => {
  let st = { ...q.ladderStart(false), level: 3 };
  for (let i = 0; i < 40; i++) st = q.ladderNext(st, { aob: 330000, loss: 0, rtt: 0.02 }, WIFI);   // narrow: tries fail
  assert.ok(st.probeEvery > q.RULES.probe, 'backed off');
  // Restored: under a cap Chrome's estimate stays near what it was (measured 390-450 kbps under 300 kbps) until a step
  // up makes it probe, then it jumps to ~2.4x the new cap (measured 1.4-1.6 Mbps at L2, 5.9-6.7 Mbps at L0).
  const held = { 3: 420000, 2: 1450000, 1: 1450000, 0: 6000000 };
  let t = 0;
  while (st.level > 0 && t < 60) { st = q.ladderNext(st, { aob: held[st.level], loss: 0, rtt: 0.01 }, WIFI); t++; }
  assert.equal(st.level, 0);
  assert.ok(t * 5 <= 100, `took ${t * 5} s`);
});

test('a failed try with two downs in a row (the queue not yet drained) still doubles the wait', () => {
  // A link that only fits L2, no availableOutgoingBitrate (Firefox / Safari): above L2 the loss is bad, and it lasts
  // three samples after each try (the queue drains), so a try ends in two downs in a row. Was 240 switches in 60 min.
  let lag = 0;
  const at = st => { if (st.level < 2) lag = 3; const loss = lag > 0 ? 0.1 : 0; if (lag > 0) lag--; return { aob: null, loss, rtt: 0.02 }; };
  let st = { ...q.ladderStart(false), level: 2 }, n = 0;
  const waits = [];
  for (let i = 0; i < 720; i++) {   // 60 min
    const was = st.level; st = q.ladderNext(st, at(st), WIFI);
    if (st.level !== was) n++;
    if (st.level > was) waits.push(st.probeEvery);
  }
  assert.ok(n <= 40, `${n} switches in 60 min`);
  assert.ok(waits.every((w, i) => i === 0 || w >= waits[i - 1]), `the wait never shrinks back: ${waits}`);
  // Two downs in a row right after a try: the second one does not reset the wait.
  let s2 = { ...q.ladderStart(false), level: 1, probeEvery: 8, sinceUp: 0, grace: 3 };
  for (let i = 0; i < 2; i++) s2 = q.ladderNext(s2, { aob: null, loss: 0.2, rtt: 0.02 }, WIFI);
  assert.deepEqual([s2.level, s2.probeEvery], [2, 16]);
  for (let i = 0; i < 2; i++) s2 = q.ladderNext(s2, { aob: null, loss: 0.2, rtt: 0.02 }, WIFI);
  assert.deepEqual([s2.level, s2.probeEvery], [3, 16], 'the second down keeps the doubled wait');
});
