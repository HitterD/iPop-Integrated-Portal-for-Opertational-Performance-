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

  h.R.onData({ text: "hello" }, "chat", { identity: other, name: "Second ICT" });
  assert.deepEqual(data(), ["in", "ctl", "chat"], "chat from another ICT in the room still shows");
  assert.equal(h.posts.filter(p => p.type === "data").at(-1).msg.from, "Second ICT", "…with who wrote it");
  h.R.onData({ text: "hi" }, "chat", { identity: me, name: "Helper" });
  assert.equal(h.posts.filter(p => p.type === "data").at(-1).msg.from, undefined, "the session's helper needs no label");

  // Files and clipboard byte streams. Like LiveKit's ByteStreamReader: async-iterable, withAbortSignal, readAll — and NO
  // cancel(). A refused stream must be read to the end (chunks thrown away), or it piles up in the page's memory.
  const stream = (n = 5) => {
    const r = { info: { mimeType: "text/plain" }, read: 0,
      withAbortSignal() { return this; }, async readAll() { return new Uint8Array(0); },
      async *[Symbol.asyncIterator]() { for (let i = 0; i < n; i++) { r.read++; yield new Uint8Array(1024); } } };
    return r;
  };
  const refused = [stream(), stream(), stream()];
  await h.R.onFile(refused[0], { identity: other });
  await h.R.onClipFile(refused[1], { identity: other });
  await h.R.onClipData(refused[2], { identity: other });
  await new Promise(r => setImmediate(r));
  assert.deepEqual(refused.map(r => r.read), [5, 5, 5], "streams from anyone else are drained and dropped");
  assert.equal(h.received.length, 0);
  const reader = stream();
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

  assert.match(read("Remote/RemoteHost.Data.cs"), /type = "chat", text = [^;]*from = msg\["from"\]/);
  assert.match(read("Ui/remote-help.js"), /addMsg\(m\.text, false, m\.from\)/);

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
