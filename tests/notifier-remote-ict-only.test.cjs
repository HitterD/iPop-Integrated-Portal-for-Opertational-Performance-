// Run with: node tests/notifier-remote-ict-only.test.cjs
// Owner rule (1.8.5): Remote help is ICT-only, and on the user's PC only THIS session's helper may control it. A second
// ICT watching the same LiveKit room ("join view only") or anyone else can chat, but their input, clipboard, files and
// commands are dropped by the hidden host page. Also: regular users never see a remote entry point.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const root = path.join(__dirname, "../src/IPop.Notifier");
const read = f => fs.readFileSync(path.join(root, f), "utf8");

function hostPage() {
  const handlers = {}, posts = [], received = [], cancelled = [];
  const win = {
    app: { post: m => posts.push(m), on: (t, h) => (handlers[t] = h), ready() {} },
    remote: { join: async () => {}, rejoin: async () => {}, readAll: async () => new Uint8Array([104, 105]), b64: () => "" },
    xfer: { onPeer: m => received.push(["xfer", m]), receive: (r, o) => received.push(["file", o.from]) },
    TextDecoder, performance: { now: () => 0 },
  };
  win.window = win;
  win.addEventListener = () => {};
  vm.createContext(win);
  vm.runInContext(read("Ui/remote-host.js"), win);
  return { win, handlers, posts, received, cancelled, R: win.remote };
}

(async () => {
  const me = "helper:11111111-1111-1111-1111-111111111111", other = "helper:22222222-2222-2222-2222-222222222222";
  const h = hostPage();
  await h.handlers.join({ info: { helperIdentity: me }, screen: {} });
  const data = () => h.posts.filter(p => p.type === "data").map(p => p.topic);

  h.R.onData({ t: "m", x: 0.5, y: 0.5 }, "in", { identity: me });
  h.R.onData({ t: "mode", mode: "control" }, "ctl", { identity: me });
  assert.deepEqual(data(), ["in", "ctl"], "the session's helper controls the PC");

  h.R.onData({ t: "m", x: 0.1, y: 0.1 }, "in", { identity: other });
  h.R.onData({ t: "bye" }, "ctl", { identity: other });
  h.R.onData({ kind: "text", text: "x" }, "clip", { identity: other });
  h.R.onData({ op: "begin" }, "xfer", { identity: other });
  h.R.onData({ t: "m" }, "in", { identity: "host:someone" });
  h.R.onData({ t: "m" }, "in", undefined);
  assert.deepEqual(data(), ["in", "ctl"], "input/commands/clipboard/file control from anyone else are dropped");
  assert.equal(h.received.length, 0);
  assert.ok(h.posts.some(p => p.type === "log" && /dropped in from helper:2222/.test(p.text)), "logged once");

  h.R.onData({ text: "hello" }, "chat", { identity: other });
  assert.deepEqual(data(), ["in", "ctl", "chat"], "chat from another ICT in the room still shows");

  // Files and clipboard byte streams.
  let cancel = 0;
  const reader = { cancel: () => { cancel++; }, info: { mimeType: "text/plain" } };
  h.R.onFile(reader, { identity: other });
  h.R.onClipFile(reader, { identity: other });
  await h.R.onClipData(reader, { identity: other });
  assert.equal(cancel, 3, "streams from anyone else are cancelled");
  assert.equal(h.received.length, 0);
  h.R.onFile(reader, { identity: me });
  assert.deepEqual(h.received, [["file", me]]);
  await h.R.onClipData(reader, { identity: me });
  assert.equal(data().at(-1), "clip");

  // A rejoin keeps (or refreshes) the identity.
  await h.handlers.rejoin({ info: { helperIdentity: me } });
  h.R.onData({ t: "m" }, "in", { identity: other });
  assert.equal(data().at(-1), "clip");

  // An older server (no helperIdentity): any helper identity, never a host or unknown one.
  const old = hostPage();
  await old.handlers.join({ info: {}, screen: {} });
  old.R.onData({ t: "m" }, "in", { identity: other });
  old.R.onData({ t: "m" }, "in", { identity: "host:x" });
  assert.deepEqual(old.posts.filter(p => p.type === "data").map(p => p.topic), ["in"]);

  // ── no remote entry point without canRemote (server-computed in /api/notifier/me) ──
  const app = read("Windows/NotifierApp.cs");
  assert.match(app, /case "remote" when device\.CanRemote && q\["device"\] is null: ShowRemoteBook\(\)/);
  assert.match(app, /case "remote" when device\.CanRemote && Guid\.TryParse/);
  assert.match(app, /OpenRemoteRequested \+= \(\) => \{ if \(device\.CanRemote\) ShowRemoteBook\(\); \}/);
  assert.match(app, /devicesItem!\.Visible = device\.IctTools/, "Devices (ICT) stays an ICT-only tray item");
  assert.match(read("Core/DeviceReporter.cs"), /CanRemote = IctTools && tools\["canRemote"\]/);
  const devices = read("Ui/devices.js");
  assert.match(devices, /\$\('#openRemote'\)\.hidden = true;/);
  assert.match(devices, /\$\('#openRemote'\)\.hidden = !me\.canRemote/);
  assert.match(read("Ui/devices.html"), /#openRemote\[hidden\]\{display:none\}/);
  console.log("notifier remote ICT-only (1.8.5): ok");
})().catch(e => { console.error(e); process.exit(1); });
