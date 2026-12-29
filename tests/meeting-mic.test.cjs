// js/meeting-rooms.js + js/meeting-audio.js: joining never waits for (or asks for) the microphone, every way it can fail is
// said and logged by name, a microphone that gives nothing is noticed, and sound the browser blocks comes back.
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const js = f => path.join(__dirname, '../src/IPop.Web/wwwroot/js', f);
const M = require(js('meeting-audio.js'));
const sdk = require(js('livekit-client.umd.js'));
const settle = async () => { for (let i = 0; i < 12; i++) await new Promise(r => setImmediate(r)); };
const err = (name, message = '') => Object.assign(new Error(message), { name });
const S = sdk.Track.Source;

function harness({ permission = 'granted', open = async () => {} } = {}) {
  const calls = [], logged = [], docListeners = new Map(), steps = [], env = { permission, open, allowPlay: true };
  class Element {
    constructor() { this.dataset = {}; this.paused = true; this.srcObject = {}; this.classList = { add() {}, remove() {}, toggle() {} }; }
    appendChild() {} remove() {}
    async play() { if (!env.allowPlay) throw err('NotAllowedError'); this.paused = false; }
  }
  const micTrack = () => ({ kind: 'audio', source: S.Microphone, isMuted: false, mediaStreamTrack: { readyState: 'live', getSettings: () => ({}) }, constraints: {},
    async mute() { this.isMuted = true; }, stop() { steps.push('stop'); } });
  class Room {
    constructor(options) {
      this.options = options; this.handlers = {}; this.remoteParticipants = new Map(); this.metadata = '';
      const pubs = new Map(), lp = this.localParticipant = {
        identity: 'me', permissions: { canPublish: true, canPublishSources: [] }, get isMicrophoneEnabled() { const p = pubs.get(S.Microphone); return !!p && !p.isMuted; }, getTrackPublication: s => pubs.get(s),
        publishTrack: async t => { steps.push(t.isMuted ? 'publish muted' : 'PUBLISH OPEN'); pubs.set(S.Microphone, { track: t, get isMuted() { return t.isMuted; } }); },
        setMicrophoneEnabled: async on => {
          if (on && !pubs.has(S.Microphone)) { await env.open(); const t = micTrack(); pubs.set(S.Microphone, { track: t, get isMuted() { return t.isMuted; } }); }
          if (pubs.has(S.Microphone)) pubs.get(S.Microphone).track.isMuted = !on;
        },
      };
      env.room = this;
    }
    on(e, fn) { this.handlers[e] = fn; return this; }
    async connect() {} async disconnect() {}
  }
  const navigator = { userAgent: 'Desktop', permissions: { query: async () => ({ state: env.permission }) },
    mediaDevices: { getUserMedia() {}, enumerateDevices: async () => [], addEventListener() {}, removeEventListener() {} } };
  const document = { body: new Element(), hidden: false, createElement: () => new Element(), getElementById: () => null, querySelectorAll: () => [],
    addEventListener: (t, fn) => { docListeners.set(fn, [...(docListeners.get(fn) || []), t]); }, removeEventListener: (t, fn) => docListeners.delete(fn) };
  const window = { LivekitClient: { ...sdk, Room, createLocalAudioTrack: async () => { await env.open(); return micTrack(); } }, ipopClientError: { audio: (...a) => logged.push(a.join(' ')) } };
  const timers = [];
  const ctx = { window, document, navigator, localStorage: { getItem: () => null, setItem() {} }, location: { protocol: 'http:' }, CSS: { escape: x => x }, TextDecoder, TextEncoder, console,
    setTimeout: (fn, ms) => { timers.push([fn, ms]); return timers.length; }, clearTimeout: id => { if (timers[id - 1]) timers[id - 1][0] = () => {}; }, setInterval: () => 1, clearInterval() {} };
  for (const f of ['meeting-audio.js', 'meeting-rooms.js']) vm.runInNewContext(fs.readFileSync(js(f), 'utf8'), ctx);
  const ref = { invokeMethodAsync: async (...a) => { calls.push(a); } };
  const last = name => calls.filter(c => c[0] === name).at(-1)?.[1];
  const speaker = () => { const e = new Element(); const track = { kind: 'audio', attach: () => e, detach: () => [e] }; env.room.handlers[sdk.RoomEvent.TrackSubscribed](track); return e; };
  return { api: window.ipopRooms, env, ref, calls, logged, steps, last, speaker, timers, click: () => [...docListeners].filter(([, t]) => t.includes('click')).forEach(([fn]) => fn()), listening: () => [...docListeners.values()].filter(t => t.includes('click')).length };
}

test('microphone already allowed: it is opened muted after the join, never with a moment of sound', async () => {
  const h = harness();
  assert.equal(await h.api.join('ws://x', 't', h.ref, {}), true);
  await settle();
  assert.deepEqual(h.steps, ['publish muted']);
  assert.equal(h.last('OnMicProblem'), undefined);
});

test('not allowed yet: joining asks nothing, Unmute does', async () => {
  const h = harness({ permission: 'prompt' });
  await h.api.join('ws://x', 't', h.ref, {});
  await settle();
  assert.deepEqual(h.steps, []);
  assert.equal(await h.api.setMic(true), true);
});

test('a microphone that never answers does not hold up the join; Unmute waits for it instead of opening a second one', async () => {
  let release; const gate = new Promise(r => { release = r; });
  const h = harness({ open: () => gate });
  assert.equal(await h.api.join('ws://x', 't', h.ref, {}), true);      // resolves while the microphone is still opening
  const on = h.api.setMic(true);
  await settle();
  assert.deepEqual(h.steps, []);
  release();
  assert.equal(await on, true);
  assert.deepEqual(h.steps, ['publish muted']);
});

test('the browser\'s question stays open: the screen points at it, and the hint goes away once it is answered', async () => {
  let release; const h = harness({ permission: 'prompt', open: () => new Promise(r => { release = r; }) });
  await h.api.join('ws://x', 't', h.ref, {});
  await settle();
  const on = h.api.setMic(true);
  await settle();
  h.timers.filter(t => t[1] === 600).forEach(t => t[0]());
  await settle();
  assert.equal(h.last('OnMicProblem'), 'asking');
  release();
  assert.equal(await on, true);
  assert.equal(h.last('OnMicProblem'), null);
});

for (const [name, message, permission, code] of [
  ['NotAllowedError', 'Permission denied', 'denied', 'denied'], ['NotAllowedError', 'Permission dismissed', 'prompt', 'dismissed'],
  ['NotAllowedError', 'Permission denied by system', 'granted', 'system'], ['NotFoundError', '', 'prompt', 'none'],
  ['NotReadableError', 'Could not start audio source', 'granted', 'busy'], ['TypeError', 'x', 'prompt', 'error'],
]) test(`Unmute fails with ${name} "${message}" (${permission}): "${code}", logged by name, and Try again works`, async () => {
  const h = harness({ permission: 'prompt', open: async () => { throw err(name, message); } });
  await h.api.join('ws://x', 't', h.ref, {});
  await settle();
  h.env.permission = permission;
  assert.equal(await h.api.setMic(true), false);
  assert.equal(h.last('OnMicProblem'), code);
  assert.deepEqual(h.logged, [`meeting-mic ${name} ${code}`]);
  assert.equal(await h.api.setMic(true), false);
  assert.equal(h.calls.filter(c => c[0] === 'OnMicProblem' && c[1] === code).length, 2, 'the same problem is told again');
  h.env.open = async () => {};
  assert.equal(await h.api.setMic(true), true);
  assert.equal(h.last('OnMicProblem'), null);
});

test('the first Unmute opens the microphone itself and publishes it once', async () => {
  const h = harness({ permission: 'prompt' });
  await h.api.join('ws://x', 't', h.ref, {});
  await settle();
  assert.equal(await h.api.setMic(true), true);
  assert.deepEqual(h.steps, ['PUBLISH OPEN']);
  assert.equal(await h.api.setMic(false), false);
  assert.equal(await h.api.setMic(true), true);
  assert.deepEqual(h.steps, ['PUBLISH OPEN'], 'later ones only mute and unmute');
});

for (const next of [false, true]) test(`left while the browser asked, then Allow: the microphone goes off at once${next ? ', also from inside the next meeting' : ''}`, async () => {
  let release; const h = harness({ permission: 'prompt', open: () => new Promise(r => { release = r; }) });
  await h.api.join('ws://x', 't', h.ref, {});
  await settle();
  const on = h.api.setMic(true);
  await settle();
  await h.api.leave();
  if (next) { await h.api.join('ws://x', 't2', h.ref, {}); await settle(); }
  const answer = release;
  answer();
  assert.equal(await on, false);
  assert.deepEqual(h.steps, ['stop']);
  if (!next) return;
  h.env.open = async () => {};
  assert.equal(await h.api.setMic(true), true, 'Unmute works in the next meeting');
  assert.deepEqual(h.steps, ['stop', 'PUBLISH OPEN']);
});

test('a dropped connection is told as "reconnecting", also when only the signal is lost', async () => {
  const h = harness();
  await h.api.join('ws://x', 't', h.ref, {});
  for (const [state, said] of [['signalReconnecting', 'reconnecting'], ['connected', 'connected'], ['reconnecting', 'reconnecting']]) {
    h.env.room.handlers[sdk.RoomEvent.ConnectionStateChanged](state);
    assert.equal(h.last('OnRoomState'), said);
  }
});

test('a microphone that fails while joining is told too', async () => {
  const h = harness({ open: async () => { throw err('NotReadableError'); } });
  assert.equal(await h.api.join('ws://x', 't', h.ref, {}), true);
  await settle();
  assert.equal(h.last('OnMicProblem'), 'busy');
});

test('blocked sound: told once, stays blocked for the earlier people when a later one plays, any click brings everyone back', async () => {
  const h = harness({ permission: 'prompt' });
  await h.api.join('ws://x', 't', h.ref, {});
  h.env.allowPlay = false;
  const a = h.speaker(); await settle();
  assert.equal(h.last('OnSoundBlocked'), true);
  h.env.allowPlay = true;
  const b = h.speaker(); await settle();
  assert.deepEqual([a.paused, b.paused], [true, false]);
  assert.equal(h.last('OnSoundBlocked'), true);
  h.click(); await settle();
  assert.equal(a.paused, false);
  assert.equal(h.last('OnSoundBlocked'), false);
  assert.equal(h.listening(), 0);
  assert.deepEqual(h.logged, ['meeting-play NotAllowedError']);
});

test('silence: exact zeros for 8 s, 45 s after a sound; a quiet room, a held check and a dismissed alert say nothing', () => {
  const s = M.createSilence();
  assert.equal(s.feed(0, 0), false);
  assert.equal(s.feed(0, 7900), false);
  assert.equal(s.feed(0, 8000), true);
  assert.equal(s.feed(0.02, 8500), false);
  assert.equal(s.feed(0, 40000), false);
  assert.equal(s.feed(0, 53500), true);
  s.dismiss();
  assert.equal(s.feed(0, 99999), false);
  const quiet = M.createSilence();
  for (let t = 0; t < 60000; t += 500) assert.equal(quiet.feed(0.0001, t), false);   // -80 dB
  const held = M.createSilence();
  held.feed(0, 0); held.hold(7000);
  assert.equal(held.feed(0, 9000), false);
});
