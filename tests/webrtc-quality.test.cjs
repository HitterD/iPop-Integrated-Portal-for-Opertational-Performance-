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

test('camera profile: Wi-Fi 720p/30 1.2 Mbps, mobile data 360p/15 300 kbps, a shared screen 180p/15 150 kbps', () => {
  const pick = o => { const p = q.cameraProfile(o); return [p.name, p.height, p.fps, p.maxBitrate]; };
  assert.deepEqual(pick({ metered: false, sharing: false, limited: false }), ['wifi', 720, 30, 1200000]);
  assert.deepEqual(pick({ metered: true, sharing: false, limited: false }), ['cell', 360, 15, 300000]);
  assert.deepEqual(pick({ metered: false, sharing: true, limited: false }), ['share', 180, 15, 150000]);
});

test('a tight link (CPU / bandwidth / round trip) steps down one level, never below the lowest', () => {
  assert.equal(q.cameraProfile({ metered: false, sharing: false, limited: true }).name, 'cell');
  assert.equal(q.cameraProfile({ metered: true, sharing: false, limited: true }).name, 'share');
  assert.equal(q.cameraProfile({ metered: true, sharing: true, limited: true }).name, 'share');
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

test('camera sender parameters: scaled from the captured height, balanced, paused = encoding off', () => {
  const p = q.cameraParams({ transactionId: 't', encodings: [{ active: true }] }, q.PROFILES[1], 720, false);
  assert.equal(p.transactionId, 't');
  assert.equal(p.degradationPreference, 'balanced');
  assert.deepEqual(p.encodings, [{ active: true, maxBitrate: 300000, maxFramerate: 15, scaleResolutionDownBy: 2 }]);
  assert.equal(q.cameraParams({}, q.PROFILES[0], 480, false).encodings[0].scaleResolutionDownBy, 1, 'never scale up');
  assert.equal(q.cameraParams({}, q.PROFILES[0], 720, true).encodings[0].active, false);
});

test('screen keeps its resolution; mobile data lowers its bitrate to 1.2 Mbps', () => {
  assert.equal(q.screenBitrateFor(false), 2500000);
  assert.equal(q.screenBitrateFor(true), 1200000);
  const t = share.tuneParams({ encodings: [{}] }, q.screenBitrateFor(true));
  assert.equal(t.encodings[0].maxBitrate, 1200000);
  assert.equal(t.degradationPreference, 'maintain-resolution');
});

test('limitedBy: qualityLimitationReason bandwidth / cpu on my video, or a round trip over 300 ms', () => {
  assert.equal(q.limitedBy([{ type: 'outbound-rtp', kind: 'video', qualityLimitationReason: 'bandwidth' }]), true);
  assert.equal(q.limitedBy([{ type: 'outbound-rtp', kind: 'video', qualityLimitationReason: 'cpu' }]), true);
  assert.equal(q.limitedBy([{ type: 'outbound-rtp', kind: 'video', qualityLimitationReason: 'none' }]), false);
  assert.equal(q.limitedBy([{ type: 'outbound-rtp', kind: 'audio', qualityLimitationReason: 'bandwidth' }]), false);
  assert.equal(q.limitedBy([{ type: 'candidate-pair', nominated: true, state: 'succeeded', currentRoundTripTime: 0.45 }]), true);
  assert.equal(q.limitedBy([{ type: 'candidate-pair', nominated: true, state: 'succeeded', currentRoundTripTime: 0.08 }]), false);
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
