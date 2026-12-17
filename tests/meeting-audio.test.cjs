// node tests/meeting-audio.test.cjs: Meeting Room sound settings and the "You're muted" check (js/meeting-audio.js).
// Pure rules (quality, mobile data, detector timing), the local watcher with a fake microphone, the remembered choice
// next to the mic/speaker choice of call-devices.js, and applying the settings to a live room without leaving it.
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const FILE = path.join(__dirname, '../src/IPop.Web/wwwroot/js/meeting-audio.js');
const M = require(FILE);
const SOURCE = fs.readFileSync(FILE, 'utf8');
const plain = x => JSON.parse(JSON.stringify(x));   // objects made inside vm contexts have another prototype

// ── pure rules ──────────────────────────────────────────────────────────────
test('every voice setting is on by default, a stored non-boolean falls back to the default', () => {
  assert.deepEqual(M.normalize(undefined), { ns: true, ec: true, agc: true, hint: true, quality: null });
  assert.deepEqual(M.normalize({ ns: false, ec: 'no', agc: 0, hint: false, quality: 'ultra' }), { ns: false, ec: true, agc: true, hint: false, quality: null });
  assert.equal(M.normalize({ quality: 'standard' }).quality, 'standard');
});

test('mobile data and Data Saver are detected, a missing or throwing API is "not metered"', () => {
  assert.equal(M.metered(null), false);
  assert.equal(M.metered({}), false);
  assert.equal(M.metered({ connection: { type: 'wifi' } }), false);
  assert.equal(M.metered({ connection: { type: 'ethernet', saveData: false } }), false);
  assert.equal(M.metered({ connection: { type: 'cellular' } }), true);
  assert.equal(M.metered({ connection: { saveData: true } }), true);
  assert.equal(M.metered({ connection: { type: 'wifi', saveData: true } }), true);
  assert.equal(M.metered({ mozConnection: { type: 'cellular' } }), true);
  assert.equal(M.metered({ get connection() { throw new Error('blocked'); } }), false);
});

test('quality: High by default, Standard on mobile data unless the person chose, a choice always wins', () => {
  const wifi = { connection: { type: 'wifi' } }, cell = { connection: { type: 'cellular' } };
  assert.deepEqual(M.resolveQuality(null, wifi), { quality: 'high', auto: true });
  assert.deepEqual(M.resolveQuality(null, {}), { quality: 'high', auto: true });
  assert.deepEqual(M.resolveQuality(null, cell), { quality: 'standard', auto: true });
  assert.deepEqual(M.resolveQuality(null, { connection: { saveData: true } }), { quality: 'standard', auto: true });
  assert.deepEqual(M.resolveQuality('high', cell), { quality: 'high', auto: false });
  assert.deepEqual(M.resolveQuality('standard', wifi), { quality: 'standard', auto: false });
});

test('publish options: Standard 24 kbps, High 48 kbps, DTX and RED on; capture options follow the switches', () => {
  assert.deepEqual(M.publishOptions('standard'), { audioPreset: { maxBitrate: 24000 }, dtx: true, red: true });
  assert.deepEqual(M.publishOptions('high'), { audioPreset: { maxBitrate: 48000 }, dtx: true, red: true });
  assert.equal(M.publishOptions('nonsense').audioPreset.maxBitrate, 48000);
  assert.deepEqual(M.captureOptions({ ns: false, ec: true, agc: false }, 'mic-1'), { deviceId: 'mic-1', echoCancellation: true, noiseSuppression: false, autoGainControl: false });
  assert.equal(M.captureOptions({ ns: true, ec: true, agc: true }, '').deviceId, undefined);
});

test('levelDb: silence is far below speech, full scale is about 0 dBFS', () => {
  assert.equal(M.levelDb(new Float32Array(256)), -100);
  const sine = Float32Array.from({ length: 1024 }, (_, i) => Math.sin(i / 8));
  assert.ok(Math.abs(M.levelDb(sine) + 3) < 0.6);
  assert.ok(M.levelDb(sine.map(x => x * 0.01)) < -40);
});

// ── the prompt's timing ─────────────────────────────────────────────────────
function run(det, db, from, to, step = 100) { let out = []; for (let t = from; t < to; t += step) { const e = det.feed(db, t); if (e) out.push([e, t]); } return out; }

test('detector: a voice shows the prompt after 1.5 s, a short burst (cough, key click) does not', () => {
  const d = M.createDetector();
  assert.deepEqual(run(d, -60, 0, 1000), []);
  assert.deepEqual(run(d, -25, 1000, 1400), []);              // 0.4 s of noise
  assert.deepEqual(run(d, -60, 1400, 3000), []);              // and quiet again: the counter drains
  const shown = run(d, -25, 3000, 5000);
  assert.equal(shown.length, 1);
  assert.equal(shown[0][0], 'show');
  assert.ok(shown[0][1] >= 4400 && shown[0][1] <= 4600, `shown at ${shown[0][1]}`);
});

test('detector: speech with short pauses still counts as talking', () => {
  const d = M.createDetector();
  let shown = null;
  for (let t = 0; t < 4000 && !shown; t += 100) shown = d.feed(Math.floor(t / 300) % 4 === 3 ? -60 : -26, t);   // 0.9 s talk, 0.3 s pause
  assert.equal(shown, 'show');
});

test('detector: the prompt leaves by itself after 6 s and stays away for a minute', () => {
  const d = M.createDetector();
  const ev = run(d, -25, 0, 100000);
  assert.deepEqual(ev.slice(0, 3).map(e => e[0]), ['show', 'hide', 'show']);
  const [show1, hide1, show2] = ev.slice(0, 3).map(e => e[1]);
  assert.ok(hide1 - show1 >= 6000 && hide1 - show1 < 6300);
  assert.ok(show2 - hide1 >= 60000 && show2 - hide1 < 62000, `came back after ${show2 - hide1} ms`);
});

test('detector: closing the prompt starts the 60 s quiet time; unmuting (reset) does not', () => {
  const d = M.createDetector();
  run(d, -25, 0, 2000);
  assert.equal(d.visible, true);
  d.dismiss(2000);
  assert.equal(d.visible, false);
  assert.deepEqual(run(d, -25, 2000, 61000), []);
  assert.equal(run(d, -25, 61000, 64000)[0][0], 'show');
  d.reset();
  assert.equal(d.visible, false);
  assert.equal(run(d, -25, 70000, 73000)[0][0], 'show');   // reset: nothing pending, no cool-down
});

test('detector: steady room noise far below speech never prompts', () => {
  const d = M.createDetector();
  assert.deepEqual(run(d, -52, 0, 120000), []);
  assert.deepEqual(run(d, -49, 120000, 180000), []);
});

// ── the local watcher, fake microphone ──────────────────────────────────────
function rig(opts = {}) {
  const log = { streams: 0, stopped: 0, closed: 0, connected: [], gum: [] };
  let level = 0.0001, clock = 0, tick = null;
  const env = {
    now: () => clock,
    getUserMedia: async c => {
      log.gum.push(c);
      if (opts.deny) throw new Error('NotAllowedError');
      log.streams++;
      return { getTracks: () => [{ stop() { log.stopped++; } }] };
    },
    AudioContext: class {
      constructor() { this.state = 'running'; }
      createAnalyser() { return { fftSize: 0, getFloatTimeDomainData: b => b.fill(level) }; }
      createMediaStreamSource() { return { connect: n => log.connected.push(n) }; }
      close() { log.closed++; return Promise.resolve(); }
    },
    setInterval: fn => { tick = fn; return 1; },
    // like the browser's: calling it as a method of another object throws (this bit the first real-browser run)
    clearInterval: function () { if (this && this.stream) throw new TypeError('Illegal invocation'); tick = null; },
  };
  const events = [];
  const w = M.createWatcher(env);
  return {
    w, log, events, cb: on => events.push(on),
    advance: ms => { clock += ms; },
    speak: ms => { level = 0.05; for (let i = 0; i < ms / 100; i++) { clock += 100; tick && tick(); } },
    quiet: ms => { level = 0.0001; for (let i = 0; i < ms / 100; i++) { clock += 100; tick && tick(); } },
    get ticking() { return !!tick; },
  };
}

test('watcher: opens its own local input while muted, tells when a voice is heard, closes it on unmute', async () => {
  const r = rig();
  assert.equal(await r.w.watch(true, { deviceId: 'mic-1', onChange: r.cb }), true);
  assert.equal(r.log.streams, 1);
  assert.deepEqual(r.log.gum[0].audio, { echoCancellation: true, noiseSuppression: true, autoGainControl: false, deviceId: { ideal: 'mic-1' } });
  r.quiet(3000);
  assert.deepEqual(r.events, []);
  r.speak(1800);
  assert.deepEqual(r.events, [true]);
  await r.w.watch(false);                                     // unmuted
  assert.deepEqual(r.events, [true, false]);                  // the prompt is told to go
  assert.equal(r.log.stopped, 1);
  assert.equal(r.log.closed, 1);
  assert.equal(r.ticking, false);
  assert.equal(r.w.active, false);
});

test('watcher: the stream only feeds an analyser (nothing is played or sent)', async () => {
  const r = rig();
  await r.w.watch(true, { onChange: r.cb });
  assert.equal(r.log.connected.length, 1);
  assert.equal(typeof r.log.connected[0].getFloatTimeDomainData, 'function');   // the analyser, not a destination
  assert.equal(r.log.gum[0].audio.deviceId, undefined);
});

test('watcher: repeated updates while muted open one input; muting again after an unmute opens a new one', async () => {
  const r = rig();
  const a = r.w.watch(true, { onChange: r.cb });
  const b = r.w.watch(true, { onChange: r.cb });              // a second room update arrives while the first is still opening
  await Promise.all([a, b]);
  await r.w.watch(true, { onChange: r.cb });
  assert.equal(r.log.streams, 1);
  await r.w.watch(false);
  await r.w.watch(true, { onChange: r.cb });
  assert.equal(r.log.streams, 2);
  assert.equal(r.log.stopped, 1);
});

test('watcher: unmuting while the input is still opening closes it again', async () => {
  const r = rig();
  const opening = r.w.watch(true, { onChange: r.cb });
  await r.w.watch(false);
  await opening;
  assert.equal(r.w.active, false);
  assert.equal(r.log.stopped, r.log.streams);
});

test('watcher: no permission or no AudioContext is silent, there is no prompt and no error', async () => {
  const denied = rig({ deny: true });
  assert.equal(await denied.w.watch(true, { onChange: denied.cb }), false);
  assert.equal(denied.w.active, false);
  const none = M.createWatcher({ getUserMedia: async () => ({ getTracks: () => [] }), AudioContext: null });
  assert.equal(await none.watch(true, {}), false);
});

test('watcher: closing the prompt keeps it away for a minute while the input stays open', async () => {
  const r = rig();
  await r.w.watch(true, { onChange: r.cb });
  r.speak(1800);
  r.w.dismiss();
  r.speak(30000);
  assert.deepEqual(r.events, [true]);
  r.speak(31000);
  assert.deepEqual(r.events, [true, true]);
});

// ── remembered choice, in the browser ──────────────────────────────────────
function browser(nav = {}, stored) {
  const store = new Map(stored ? [['ipop.call.audio.v1', JSON.stringify(stored)]] : []);
  const window = {};
  const localStorage = { getItem: k => (store.has(k) ? store.get(k) : null), setItem: (k, v) => store.set(k, String(v)) };
  vm.runInNewContext(SOURCE, { window, navigator: nav, localStorage, console, setInterval, clearInterval, Float32Array });
  return { api: window.ipopMeetingAudio, raw: () => JSON.parse(store.get('ipop.call.audio.v1') || 'null') };
}

test('first run: everything on, High on Wi-Fi', () => {
  const { api } = browser({ connection: { type: 'wifi' } });
  assert.deepEqual(plain(api.get()), { ns: true, ec: true, agc: true, hint: true, quality: 'high', qualityAuto: true, metered: false, bitrate: 48000 });
});

test('a switch turned off is remembered and survives a reload; the others stay on', () => {
  const b = browser();
  b.api.set({ agc: false });
  const again = browser({}, b.raw()).api.get();
  assert.equal(again.agc, false);
  assert.equal(again.ns, true); assert.equal(again.ec, true); assert.equal(again.hint, true);
});

test('mobile data starts on Standard, an explicit High stays High there, Reset goes back to automatic', () => {
  const cell = { connection: { type: 'cellular' } };
  const b = browser(cell);
  assert.deepEqual([b.api.get().quality, b.api.get().qualityAuto, b.api.get().metered, b.api.get().bitrate], ['standard', true, true, 24000]);
  b.api.set({ quality: 'high' });
  assert.deepEqual([b.api.get().quality, b.api.get().qualityAuto], ['high', false]);
  assert.equal(browser(cell, b.raw()).api.get().quality, 'high');
  b.api.reset();
  assert.deepEqual([b.api.get().quality, b.api.get().qualityAuto], ['standard', true]);
});

test('sound settings sit next to the mic/speaker choice in ipop.call.audio.v1 and never overwrite it', () => {
  const b = browser({}, { input: 'mic-7', output: 'spk-2', route: 'bluetooth' });
  b.api.set({ ns: false, quality: 'standard' });
  assert.deepEqual(b.raw(), { input: 'mic-7', output: 'spk-2', route: 'bluetooth', sound: { ns: false, ec: true, agc: true, hint: true, quality: 'standard' } });
  b.api.reset();
  assert.deepEqual(b.raw(), { input: 'mic-7', output: 'spk-2', route: 'bluetooth' });
});

test('a corrupt stored value or a blocked storage does not throw', () => {
  const store = { getItem: () => '{nope', setItem: () => { throw new Error('quota'); } };
  const window = {};
  vm.runInNewContext(SOURCE, { window, navigator: {}, localStorage: store, console, setInterval, clearInterval, Float32Array });
  assert.equal(window.ipopMeetingAudio.get().ns, true);
  assert.doesNotThrow(() => window.ipopMeetingAudio.set({ ns: false }));
});

test('the "tell me" switch off means the watcher is never opened', async () => {
  const opened = [];
  const window = {};
  const store = new Map([['ipop.call.audio.v1', JSON.stringify({ sound: { hint: false } })]]);
  vm.runInNewContext(SOURCE, { window, navigator: { mediaDevices: { getUserMedia: async () => { opened.push(1); return { getTracks: () => [] }; } } },
    localStorage: { getItem: k => store.get(k) ?? null, setItem: (k, v) => store.set(k, v) }, console, setInterval, clearInterval, Float32Array, AudioContext: class {} });
  assert.equal(await window.ipopMeetingAudio.watchMuted(true, {}), false);
  assert.deepEqual(opened, []);
});

// ── applying to a live room ─────────────────────────────────────────────────
function liveRoom({ honours = true, muted = false } = {}) {
  const settings = { echoCancellation: true, noiseSuppression: true, autoGainControl: true };
  const calls = [];
  const sender = { params: { encodings: [{ maxBitrate: 48000 }] }, getParameters() { return JSON.parse(JSON.stringify(this.params)); }, async setParameters(p) { calls.push(['setParameters', p.encodings[0].maxBitrate]); this.params = p; } };
  const mediaStreamTrack = { enabled: !muted, getSettings: () => ({ ...settings, deviceId: 'mic-live' }) };
  sender.replaceTrack = async t => { calls.push(['replaceTrack', t && t.enabled]); };
  const track = { mediaStreamTrack, sender, constraints: { deviceId: 'mic-live', echoCancellation: true, noiseSuppression: true, autoGainControl: true }, pendingDeviceChange: false,
    async applyConstraints(c) { calls.push(['applyConstraints', c]); if (honours) Object.assign(settings, c); },
    async restartTrack(c) { calls.push(['restartTrack', c]); Object.assign(settings, { echoCancellation: c.echoCancellation, noiseSuppression: c.noiseSuppression, autoGainControl: c.autoGainControl }); mediaStreamTrack.enabled = true; } };   // like LiveKit: the new track is enabled when it goes on the sender
  const room = { options: { audioCaptureDefaults: { echoCancellation: true }, publishDefaults: {} },
    localParticipant: { getTrackPublication: () => ({ track, isMuted: muted }) } };
  return { room, calls, track, settings, mediaStreamTrack, sender };
}

test('turning a switch off re-captures the live mic with applyConstraints, no restart, and sets the Opus bitrate', async () => {
  const b = browser({ connection: { type: 'wifi' } });
  const live = liveRoom();
  b.api.set({ ns: false, quality: 'standard' });
  await b.api.applyToRoom(live.room, 'mic');
  assert.deepEqual(plain(live.calls[0]), ['applyConstraints', { echoCancellation: true, noiseSuppression: false, autoGainControl: true }]);
  assert.equal(live.calls.some(c => c[0] === 'replaceTrack'), false);
  assert.equal(live.calls.some(c => c[0] === 'restartTrack'), false);
  assert.deepEqual(live.calls.at(-1), ['setParameters', 24000]);
  assert.equal(live.room.options.audioCaptureDefaults.noiseSuppression, false);   // used again after an unmute that re-opens the mic
  assert.deepEqual(plain(live.room.options.publishDefaults.audioPreset), { maxBitrate: 24000 });
});

test('a browser that ignores applyConstraints gets a restartTrack (replaceTrack, still in the meeting)', async () => {
  const b = browser();
  const live = liveRoom({ honours: false });
  b.api.set({ ec: false });
  await b.api.applyToRoom(live.room, 'mic');
  assert.deepEqual(live.calls.map(c => c[0]), ['applyConstraints', 'restartTrack']);
  assert.equal(live.settings.echoCancellation, false);
  assert.equal(live.calls[1][1].deviceId, 'mic-live');   // the microphone the track is on, not a stale selection
});

test('a MUTED mic is never re-captured: LiveKit would put the new enabled track on the sender before muting it', async () => {
  const b = browser();
  const live = liveRoom({ honours: false, muted: true });
  b.api.set({ agc: false });
  await b.api.applyToRoom(live.room, 'mic');
  assert.equal(live.calls.some(c => c[0] === 'restartTrack' || c[0] === 'replaceTrack'), false);   // nothing reaches the sender
  assert.equal(live.mediaStreamTrack.enabled, false);
  // LiveKit re-acquires with the track's constraints when the mic is unmuted (pendingDeviceChange)
  assert.equal(live.track.pendingDeviceChange, true);
  assert.deepEqual(plain(live.track.constraints), { deviceId: 'mic-live', echoCancellation: true, noiseSuppression: true, autoGainControl: false });
});

test('a muted mic still gets the new Opus bitrate at once (that sends nothing new)', async () => {
  const b = browser();
  const live = liveRoom({ muted: true });
  b.api.set({ quality: 'standard' });
  await b.api.applyToRoom(live.room, 'mic');
  assert.deepEqual(live.calls.at(-1), ['setParameters', 24000]);
});

test('deviceIdOf: the microphone a track is on, or is about to move to while muted', () => {
  const settings = { deviceId: 'live-id' };
  const t = c => ({ constraints: c, mediaStreamTrack: { getSettings: () => settings } });
  assert.equal(M.deviceIdOf(t({ deviceId: 'new-id' })), 'new-id');          // switchActiveDevice while muted: pending, the capture is still the old one
  assert.equal(M.deviceIdOf(t({ deviceId: { exact: 'x' } })), 'x');
  assert.equal(M.deviceIdOf(t({ deviceId: { ideal: 'y' } })), 'y');
  assert.equal(M.deviceIdOf(t({})), 'live-id');
  assert.equal(M.deviceIdOf({ mediaStreamTrack: { getSettings: () => ({}) } }), undefined);
});

test('nothing to change: no capture work and no bitrate call', async () => {
  const b = browser();
  const live = liveRoom();
  await b.api.applyToRoom(live.room, 'mic');
  assert.deepEqual(live.calls, []);
  await b.api.applyToRoom(null, 'mic');   // not in a room: no-op
});

test('a capture change closes the muted check first (Chrome shares processing between captures of one microphone) and it can open again', async () => {
  const log = { opened: 0, stopped: 0 };
  const store = new Map();
  const window = { AudioContext: class { createAnalyser() { return { getFloatTimeDomainData() {} }; } createMediaStreamSource() { return { connect() {} }; } close() {} } };
  vm.runInNewContext(SOURCE, { window, console, setInterval: () => 1, clearInterval() {}, Float32Array,
    navigator: { mediaDevices: { getUserMedia: async () => { log.opened++; return { getTracks: () => [{ stop() { log.stopped++; } }] }; } } },
    localStorage: { getItem: k => store.get(k) ?? null, setItem: (k, v) => store.set(k, v) },
  });
  const a = window.ipopMeetingAudio;
  await a.watchMuted(true, { onChange() {} });
  assert.deepEqual([log.opened, log.stopped, a.watching()], [1, 0, true]);
  const live = liveRoom({ honours: false });
  a.set({ ns: false });
  await a.applyToRoom(live.room, 'mic');
  assert.deepEqual([log.stopped, a.watching()], [1, false]);   // closed before the re-capture
  assert.equal(live.calls.some(c => c[0] === 'restartTrack'), true);
  await a.watchMuted(true, { onChange() {} });                 // the room's next update opens it again
  assert.deepEqual([log.opened, a.watching()], [2, true]);
});

// ── follows the microphone, refused input, hold ─────────────────────────────
function rig2() {
  const log = { opened: [], tracks: [] };
  let clock = 0;
  const env = {
    now: () => clock,
    getUserMedia: async c => {
      log.opened.push(c.audio.deviceId && c.audio.deviceId.ideal);
      if (log.deny) throw new Error('NotAllowedError');
      const listeners = {};
      const tr = { stopped: false, stop() { this.stopped = true; }, addEventListener(ev, fn) { listeners[ev] = fn; }, end() { listeners.ended && listeners.ended(); } };
      log.tracks.push(tr);
      return { getTracks: () => [tr] };
    },
    AudioContext: class { createAnalyser() { return { getFloatTimeDomainData() {} }; } createMediaStreamSource() { return { connect() {} }; } close() {} },
    setInterval: () => 1, clearInterval() {},
  };
  return { w: M.createWatcher(env), log, advance: ms => { clock += ms; } };
}

test('watcher: a manual mic pick or a headset hot-swap while muted moves the check to the new microphone', async () => {
  const r = rig2();
  await r.w.watch(true, { deviceId: 'mic-a', onChange() {} });
  await r.w.watch(true, { deviceId: 'mic-a', onChange() {} });          // a room update with the same microphone: nothing
  assert.deepEqual(r.log.opened, ['mic-a']);
  await r.w.watch(true, { deviceId: 'mic-b', onChange() {} });
  assert.deepEqual(r.log.opened, ['mic-a', 'mic-b']);
  assert.equal(r.log.tracks[0].stopped, true);                           // the old input is closed, not left open
  assert.equal(r.log.tracks[1].stopped, false);
  assert.equal(r.w.active, true);
});

test('watcher: a microphone that ends (unplugged) closes the check; it is not reopened on the very next update', async () => {
  const r = rig2();
  await r.w.watch(true, { deviceId: 'mic-a', onChange() {} });
  r.log.tracks[0].end();
  assert.equal(r.w.active, false);
  assert.equal(r.log.tracks[0].stopped, true);
  await r.w.watch(true, { deviceId: 'mic-a', onChange() {} });
  assert.equal(r.log.opened.length, 1);                                  // a few seconds of quiet first
  r.advance(3100);
  await r.w.watch(true, { deviceId: 'mic-b', onChange() {} });
  assert.deepEqual(r.log.opened, ['mic-a', 'mic-b']);
});

test('watcher: a refused input is not asked for again on every room update (15 s)', async () => {
  const r = rig2();
  r.log.deny = true;
  for (let i = 0; i < 5; i++) await r.w.watch(true, { deviceId: 'mic-a', onChange() {} });
  assert.equal(r.log.opened.length, 1);
  r.advance(15100);
  await r.w.watch(true, { deviceId: 'mic-a', onChange() {} });
  assert.equal(r.log.opened.length, 2);
});

function holdBrowser() {
  const opened = [], stopped = [];
  const listeners = {};
  const document = { hidden: false, addEventListener: (ev, fn) => { listeners[ev] = fn; } };
  const store = new Map();
  const window = { AudioContext: class { createAnalyser() { return { getFloatTimeDomainData() {} }; } createMediaStreamSource() { return { connect() {} }; } close() {} } };
  vm.runInNewContext(SOURCE, { window, document, console, setInterval: () => 1, clearInterval() {}, Float32Array,
    navigator: { mediaDevices: { getUserMedia: async () => { opened.push(1); const t = { stop() { stopped.push(1); } }; return { getTracks: () => [t] }; } } },
    localStorage: { getItem: k => store.get(k) ?? null, setItem: (k, v) => store.set(k, v) } });
  return { a: window.ipopMeetingAudio, document, listeners, opened, stopped };
}

test('hold: a minimized meeting closes the check and restoring opens it again; the prompt is told to go', async () => {
  const h = holdBrowser(); const events = [];
  await h.a.watchMuted(true, { onChange: v => events.push(v) });
  assert.equal(h.a.watching(), true);
  h.a.setHold(true);
  assert.deepEqual([h.a.watching(), h.stopped.length], [false, 1]);
  await h.a.watchMuted(true, { onChange: v => events.push(v) });       // room updates while minimized must not open it
  assert.equal(h.opened.length, 1);
  h.a.setHold(false);
  await new Promise(r => setImmediate(r));
  assert.deepEqual([h.a.watching(), h.opened.length], [true, 2]);
});

test('hold: a hidden tab pauses the check and showing it again resumes', async () => {
  const h = holdBrowser();
  await h.a.watchMuted(true, { onChange() {} });
  h.document.hidden = true; h.listeners.visibilitychange();
  assert.equal(h.a.watching(), false);
  h.document.hidden = false; h.listeners.visibilitychange();
  await new Promise(r => setImmediate(r));
  assert.equal(h.a.watching(), true);
});

test('hold: unmuted (or the switch off) stays closed after a restore', async () => {
  const h = holdBrowser();
  await h.a.watchMuted(false, {});
  h.a.setHold(true); h.a.setHold(false);
  await new Promise(r => setImmediate(r));
  assert.equal(h.opened.length, 0);
});

test('a stored array is not a settings object', () => {
  const store = new Map([['ipop.call.audio.v1', '[1,2]']]);
  const window = {};
  vm.runInNewContext(SOURCE, { window, navigator: {}, console, setInterval, clearInterval, Float32Array,
    localStorage: { getItem: k => store.get(k) ?? null, setItem: (k, v) => store.set(k, v) } });
  window.ipopMeetingAudio.set({ ns: false });
  assert.deepEqual(JSON.parse(store.get('ipop.call.audio.v1')), { sound: { ns: false, ec: true, agc: true, hint: true, quality: null } });
});
