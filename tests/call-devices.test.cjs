// js/call-devices.js: one selection for 1:1, group and Meeting Room calls; picker list without duplicate
// "Default - X" entries; headset hot-swap with Undo; devices reset when a call really ends.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const src = fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot/js/call-devices.js'), 'utf8');
const dev = (kind, deviceId, label, groupId = deviceId) => ({ kind, deviceId, label, groupId });
// Objects built inside the vm context have another Object.prototype: compare them as plain JSON.
const plain = x => JSON.parse(JSON.stringify(x));
const sleep = ms => new Promise(r => setTimeout(r, ms));

function harness(devices) {
  const listeners = [];
  const wake = [];
  const mediaDevices = {
    list: devices,
    enumerateDevices: async () => mediaDevices.list.slice(),
    addEventListener: (type, fn) => { if (type === 'devicechange') listeners.push(fn); },
  };
  const window = { ipopWakeLock: { set: on => wake.push(on) } };
  vm.runInNewContext(src, { window, navigator: { mediaDevices }, HTMLMediaElement: { prototype: { setSinkId() {} } }, console, setTimeout, clearTimeout });
  const told = [];
  window.ipopCallDevices.setNotifier({ invokeMethodAsync: async (m, msg, canUndo) => { told.push([m, msg, canUndo]); } });
  const pipe = (fail = {}) => {
    const p = { calls: [], input: async id => { p.calls.push(['input', id]); return !fail.input; }, output: async id => { p.calls.push(['output', id]); return !fail.output; } };
    return p;
  };
  const plug = async list => { mediaDevices.list = list; listeners.forEach(fn => fn()); await sleep(600); };
  return { api: window.ipopCallDevices, pipe, plug, told, wake, mediaDevices };
}

const base = [
  dev('audioinput', 'default', 'Default - Mic A', 'g1'), dev('audioinput', 'mic-a', 'Mic A', 'g1'),
  dev('audiooutput', 'default', 'Default - Speakers A', 'g2'), dev('audiooutput', 'spk-a', 'Speakers A', 'g2'),
];

test('picker list: Chrome\'s "Default - X" and the real X are one entry', async () => {
  const h = harness(base);
  const d = await h.api.describe();
  assert.deepEqual(plain(d.inputs), [{ id: '', label: 'Default - Mic A' }]);
  assert.deepEqual(plain(d.outputs), [{ id: '', label: 'Default - Speakers A' }]);
  assert.equal(d.inputId, '');
});

test('picker list: a different device with its own label stays', async () => {
  const h = harness([...base, dev('audioinput', 'usb', 'USB Headset')]);
  const d = await h.api.describe();
  assert.deepEqual(plain(d.inputs.map(x => x.label)), ['Default - Mic A', 'USB Headset']);
});

test('the picker reads the selection: a deduplicated real id shows as the default entry', async () => {
  const h = harness(base);
  const p = h.pipe(); h.api.attach(p);
  assert.equal(await h.api.setInput('mic-a'), true);
  assert.equal((await h.api.describe()).inputId, '');
  assert.equal(await h.api.setInput('usb'), true);
  assert.equal((await h.api.describe()).inputId, 'usb');
});

test('a device that cannot be used leaves the selection untouched', async () => {
  const h = harness(base);
  h.api.attach(h.pipe({ input: true, output: true }));
  assert.equal(await h.api.setInput('usb'), false);
  assert.equal(await h.api.setOutput('spk-b'), false);
  assert.deepEqual(plain(h.api.selected()), { input: null, output: null });
});

test('reset: a call end forgets the devices, a rebuild/upgrade (keep) does not; wake lock follows the pipes', async () => {
  const h = harness(base);
  const p = h.pipe(), q = h.pipe();
  h.api.attach(p);
  await h.api.setInput('usb'); await h.api.setOutput('spk-b');
  h.api.detach(p, true);
  assert.equal(h.api.selected().input, 'usb');
  h.api.attach(q);
  h.api.detach(q, false);
  assert.deepEqual(plain(h.api.selected()), { input: null, output: null });
  assert.deepEqual(plain(h.wake), [true, false, true, false]);
});

test('a second call path leaving does not reset while another is live', async () => {
  const h = harness(base);
  const p = h.pipe(), q = h.pipe();
  h.api.attach(p); h.api.attach(q);
  await h.api.setInput('usb');
  h.api.detach(q, false);
  assert.equal(h.api.selected().input, 'usb');
  assert.deepEqual(plain(h.wake), [true]);
});

test('hot-swap: plugged-in headset → mic and speaker move, "Switched to" toast, Undo restores', async () => {
  const h = harness(base);
  const p = h.pipe(); h.api.attach(p);
  await sleep(50);
  await h.plug([...base, dev('audioinput', 'bt-in', 'BT Headset (Hands-Free)', 'g9'), dev('audiooutput', 'bt-out', 'BT Headset (Stereo)', 'g9')]);
  assert.deepEqual(plain(p.calls), [['output', 'bt-out'], ['input', 'bt-in']]);
  assert.deepEqual(plain(h.api.selected()), { input: 'bt-in', output: 'bt-out' });
  assert.deepEqual(plain(h.told), [['OnDeviceSwitched', 'Switched to BT Headset (Hands-Free)', true]]);
  assert.equal(await h.api.undo(), true);
  assert.deepEqual(plain(h.api.selected()), { input: null, output: null });
  assert.equal(await h.api.undo(), false);   // nothing left to undo
});

test('hot-swap: the device in use is pulled → default, no Undo offered', async () => {
  const h = harness([...base, dev('audioinput', 'usb', 'USB Headset')]);
  const p = h.pipe(); h.api.attach(p);
  await sleep(50);
  await h.api.setInput('usb');
  await h.plug(base);
  assert.equal(h.api.selected().input, null);
  assert.deepEqual(plain(h.told), [['OnDeviceSwitched', 'Switched to Mic A', false]]);
  assert.equal(await h.api.undo(), false);
});

test('hot-swap: nothing changes for an unrelated devicechange or when no call is live', async () => {
  const h = harness(base);
  await h.plug([...base, dev('audioinput', 'late', 'Late Mic')]);   // no pipe attached
  assert.deepEqual(plain(h.told), []);
  const p = h.pipe(); h.api.attach(p);
  await sleep(50);
  await h.plug([...base, dev('audioinput', 'late', 'Late Mic')]);
  assert.deepEqual(plain(h.told), []);
  assert.deepEqual(plain(p.calls), []);
});

test('hang-up in the middle of a swap: no selection change, no "Switched to" toast', async () => {
  const h = harness(base);
  let release;
  const p = h.pipe();
  p.output = async id => { p.calls.push(['output', id]); await new Promise(r => { release = r; }); return true; };   // slow device switch
  h.api.attach(p);
  await sleep(50);
  const plugged = [...base, dev('audioinput', 'bt-in', 'BT Headset'), dev('audiooutput', 'bt-out', 'BT Headset')];
  const swapping = h.plug(plugged);
  await sleep(450);                        // swap is now waiting on the speaker switch
  h.api.detach(p, false);                  // the call ends
  release();
  await swapping; await sleep(100);
  assert.deepEqual(plain(h.api.selected()), { input: null, output: null });
  assert.deepEqual(plain(h.told), []);
  assert.deepEqual(plain(p.calls), [['output', 'bt-out']]);   // never went on to the mic
});

test('hang-up while a manual pick is in flight does not leak into the next call', async () => {
  const h = harness(base);
  let release;
  const p = h.pipe();
  p.input = async () => { await new Promise(r => { release = r; }); return true; };
  h.api.attach(p);
  const pick = h.api.setInput('usb');
  await sleep(10);
  h.api.detach(p, false);
  release();
  assert.equal(await pick, false);
  assert.equal(h.api.selected().input, null);
});

test('a manual pick replaces what Undo would restore', async () => {
  const h = harness(base);
  const p = h.pipe(); h.api.attach(p);
  await sleep(50);
  await h.plug([...base, dev('audioinput', 'bt-in', 'BT Headset', 'g9')]);
  assert.equal(h.api.selected().input, 'bt-in');
  assert.equal(await h.api.setInput('usb'), true);        // the user picks another mic by hand
  assert.equal(await h.api.undo(), false);                // Undo must not overwrite it
  assert.equal(h.api.selected().input, 'usb');
});

// ── follow the default; only a headset takes over (owner decisions 3 and 14, 2026-12-29) ──
const spk = [dev('audiooutput', 'spk-a', 'Speakers A', 'g2'), dev('audioinput', 'mic-a', 'Mic A', 'g1')];
const withDefault = (list, input, output) => {
  const e = (kind, id) => { const d = list.find(x => x.kind === kind && x.deviceId === id); return dev(kind, 'default', 'Default - ' + d.label, d.groupId); };
  return [e('audioinput', input), e('audiooutput', output), ...list];
};
const hdmi = dev('audiooutput', 'hdmi', 'DELL U2720Q (NVIDIA High Definition Audio)', 'g7');
const dock = [dev('audioinput', 'dock-in', 'Headset Microphone (Realtek USB2.0 Audio)', 'g8'), dev('audiooutput', 'dock-out', 'Headset Earphone (Realtek USB2.0 Audio)', 'g8')];

async function live(list) { const h = harness(list), p = h.pipe(); h.api.attach(p); await sleep(50); return { h, p }; }

test('a monitor or a dock that is plugged in never takes the sound', async () => {
  const { h, p } = await live(withDefault(spk, 'mic-a', 'spk-a'));
  await h.plug(withDefault([...spk, hdmi, ...dock], 'mic-a', 'spk-a'));
  assert.deepEqual(p.calls, []);
  assert.deepEqual(h.told, []);
});

test('Windows makes a new monitor the default: the call stays where it was, without a word', async () => {
  const { h, p } = await live(withDefault(spk, 'mic-a', 'spk-a'));
  await h.plug(withDefault([...spk, hdmi], 'mic-a', 'spk-a'));
  await h.plug(withDefault([...spk, hdmi], 'mic-a', 'hdmi'));      // the default moves a moment later
  assert.deepEqual(plain(p.calls), [['output', 'spk-a']]);          // pinned: "default" would now be the monitor
  assert.deepEqual(h.told, []);
});

test('the person changes the Windows default: the call follows, mic and speaker', async () => {
  const usb = [dev('audioinput', 'cam', 'Microphone (C920)', 'g5'), dev('audiooutput', 'desk', 'Speakers (Desk)', 'g6')];
  const { h, p } = await live(withDefault([...spk, ...usb], 'mic-a', 'spk-a'));
  await h.plug(withDefault([...spk, ...usb], 'cam', 'desk'));
  assert.deepEqual(plain(p.calls), [['output', null], ['input', null]]);   // opened again on the new default
  assert.deepEqual(plain(h.told), [['OnDeviceSwitched', 'Switched to Microphone (C920)', false]]);
});

test('a device picked by hand wins over a changed default until the call ends', async () => {
  const usb = [dev('audioinput', 'cam', 'Microphone (C920)', 'g5'), dev('audiooutput', 'desk', 'Speakers (Desk)', 'g6')];
  const { h, p } = await live(withDefault([...spk, ...usb], 'mic-a', 'spk-a'));
  await h.api.setInput('mic-a'); await h.api.setOutput('spk-a');
  p.calls.length = 0;
  await h.plug(withDefault([...spk, ...usb], 'cam', 'desk'));
  assert.deepEqual(p.calls, []);
});

test('headset plugged in and made the default by Windows: one move, Undo really goes back, pulling it out returns to the laptop', async () => {
  const hs = [dev('audioinput', 'hs-in', 'Headset (Jabra Evolve2)', 'g9'), dev('audiooutput', 'hs-out', 'Headphones (Jabra Evolve2)', 'g9')];
  const { h, p } = await live(withDefault(spk, 'mic-a', 'spk-a'));
  await h.plug(withDefault([...spk, ...hs], 'hs-in', 'hs-out'));
  assert.deepEqual(plain(p.calls), [['output', 'hs-out'], ['input', 'hs-in']]);
  assert.equal(h.told.length, 1);
  assert.equal(await h.api.undo(), true);
  assert.deepEqual(plain(h.api.selected()), { input: 'mic-a', output: 'spk-a' });   // not "default", which is the headset now

  const two = await live(withDefault([...spk, ...hs], 'hs-in', 'hs-out'));          // joined with the headset on
  await two.h.plug(withDefault(spk, 'mic-a', 'spk-a'));
  assert.deepEqual(plain(two.p.calls), [['output', null], ['input', null]]);
  assert.deepEqual(plain(two.h.told), [['OnDeviceSwitched', 'Switched to Mic A', false]]);
});

test('Undo before Windows makes the headset the default: the call stays on the laptop', async () => {
  const hs = [dev('audioinput', 'hs-in', 'Headset (Jabra Evolve2)', 'g9'), dev('audiooutput', 'hs-out', 'Headphones (Jabra Evolve2)', 'g9')];
  const { h, p } = await live(withDefault(spk, 'mic-a', 'spk-a'));
  await h.plug(withDefault([...spk, ...hs], 'mic-a', 'spk-a'));
  assert.equal(await h.api.undo(), true);
  p.calls.length = 0; h.told.length = 0;
  await h.plug(withDefault([...spk, ...hs], 'hs-in', 'hs-out'));   // a moment later
  assert.deepEqual(plain(p.calls), [['output', 'spk-a'], ['input', 'mic-a']]);
  assert.deepEqual(h.told, []);
});

test('headset pulled out while a monitor becomes the default: back to the laptop, not the monitor', async () => {
  const laptop = [dev('audioinput', 'mic-a', 'Microphone Array (Realtek(R) Audio)', 'g1'), dev('audiooutput', 'spk-a', 'Speakers (Realtek(R) Audio)', 'g1')];
  const hs = dev('audiooutput', 'hs-out', 'Headphones (Jabra Evolve2)', 'g9');
  const { h, p } = await live(withDefault([...laptop, hdmi, hs], 'mic-a', 'hs-out'));
  await h.plug(withDefault([...laptop, hdmi], 'mic-a', 'hdmi'));
  assert.deepEqual(plain(p.calls), [['output', 'spk-a']]);
});

test('Firefox has no "default" device: the first one listed is the default, and moving back to it works', async () => {
  const h = harness(spk), moved = [];
  const room = { switchActiveDevice: async (kind, id) => { moved.push([kind, id]); return true; } };
  assert.equal(await h.api.moveRoom(room, 'audioinput', null), true);
  assert.equal(await h.api.moveRoom(room, 'audiooutput', null), true);
  assert.deepEqual(moved, [['audioinput', 'mic-a'], ['audiooutput', '']]);
  const chrome = harness(withDefault(spk, 'mic-a', 'spk-a')); moved.length = 0;
  await chrome.api.moveRoom(room, 'audioinput', null); await chrome.api.moveRoom(room, 'audiooutput', 'spk-a');
  assert.deepEqual(moved, [['audioinput', 'default'], ['audiooutput', 'spk-a']]);
});

test('joined before the microphone was allowed: after refresh() a headset still takes over', async () => {
  const hidden = [dev('audioinput', '', ''), dev('audiooutput', '', '')];
  const h = harness(hidden), p = h.pipe(); h.api.attach(p); await sleep(30);
  h.mediaDevices.list = withDefault(spk, 'mic-a', 'spk-a');
  await h.api.refresh();
  await h.plug(withDefault([...spk, dev('audioinput', 'hs', 'USB Headset', 'g9')], 'mic-a', 'spk-a'));
  assert.deepEqual(plain(p.calls), [['input', 'hs']]);
});
