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
  return { api: window.ipopCallDevices, pipe, plug, told, wake };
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
