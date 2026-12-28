// Run with: node tests/notifier-remote-switch.test.cjs
// 1.8.3 review: a monitor switch that fails must not end the session. Every host page uses the same LiveKit identity,
// so the new page's connect replaces the page that is sharing; it must capture FIRST, so a capture that fails fails
// while the old page is still in the room. The app then falls back to the old monitor.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const root = path.join(__dirname, "../src/IPop.Notifier");
const read = f => fs.readFileSync(path.join(root, f), "utf8");

// ── behaviour: remote.js host join order, with LiveKit and getDisplayMedia stubbed ──
async function hostJoin({ captureFails }) {
  const order = [];
  class Room {
    constructor() { this.localParticipant = { publishTrack: async () => { order.push("publish"); return { track: {} }; }, unpublishTrack: async () => {} }; this.engine = {}; }
    on() {} registerByteStreamHandler() {}
    async connect() { order.push("connect"); }
    async disconnect() {}
  }
  const track = { getSettings: () => ({ width: 1920, height: 1080, frameRate: 60 }), stop() { order.push("stop"); } };
  const win = {
    LivekitClient: { Room, RoomEvent: {}, Track: { Source: { ScreenShare: "screen_share" } }, ScreenSharePresets: { h1080fps15: {} }, LocalVideoTrack: class { constructor(m) { this.mediaStreamTrack = m; } } },
    app: { post: () => {} },
    navigator: { mediaDevices: { getDisplayMedia: async () => { order.push("capture"); if (captureFails) throw new Error("NotAllowedError"); return { getVideoTracks: () => [track] }; } } },
    TextEncoder, TextDecoder, setTimeout, clearTimeout, Promise,
  };
  win.window = win;
  vm.createContext(win);
  vm.runInContext(read("Ui/remote.js"), win);
  const R = win.remote;
  let err = null;
  try { await R.join({ role: "host", mode: "control", url: "ws://x", token: "t" }, "smooth", {}); } catch (e) { err = e; }
  return { order, err, connected: R.connected };
}

(async () => {
  const ok = await hostJoin({ captureFails: false });
  assert.deepEqual(ok.order.slice(0, 3), ["capture", "connect", "publish"], "capture → connect → publish");
  assert.equal(ok.order.filter(x => x === "capture").length, 1, "the screen is captured once (the first track is reused)");
  assert.equal(ok.connected, true);

  const bad = await hostJoin({ captureFails: true });
  assert.ok(bad.err, "a failed capture fails the join");
  assert.ok(!bad.order.includes("connect"), "…before connecting, so the page that is sharing is not replaced");
  assert.equal(bad.connected, false);

  // ── host app wiring (the switch state itself: tests/IPop.Tests/MonitorSwitchTests.cs) ──
  const mon = read("Remote/RemoteHost.Monitor.cs");
  const host = read("Remote/RemoteHost.cs");
  assert.match(host, /private int monitor => sw\.Current;/, "`monitor` is the switch's committed monitor, never set ahead");
  assert.match(mon, /var outcome = sw\.Shared\(from\);/, "Shared passes the page that shares (1.8.4: only the new page commits)");
  assert.match(host, /Shared\(from, m\);/);
  assert.match(host, /case "connected":\s*sw\.PageConnected\(from\);/);
  assert.match(host, /if \(sw\.Active && ReferenceEquals\(from, sw\.NewPage\)\) \{ SwitchFailed\(/, "the new page failing falls back, not EndAsync");
  assert.match(mon, /if \(join is null\) \{ SwitchFailed\(/, "a /join failure during the switch falls back");
  assert.match(mon, /SwitchFailed\(\$"not sharing within[^;]*connected: sw\.NewPageConnected\)/, "the deadline rejoins only if the new page had entered the room");
  const failed = mon.slice(mon.indexOf("private void SwitchFailed"), mon.indexOf("private void Retire"));
  assert.doesNotMatch(failed, /EndAsync/, "the session never ends on a failed switch");
  assert.match(failed, /page = back;/);
  assert.match(failed, /SendMonitors\(\)/);
  assert.match(mon, /TakeUntoldFailure\(\) is \{ \} untold/, "a failure lost during the rejoin is told again");
  assert.match(read("Ui/remote-host.js"), /connected: !!R\.connected/);
  assert.match(read("Ui/remote.js"), /if \(R\.role === 'host'\) post\(\{ type: 'connected' \}\)/);

  // ── display changes are settled into one switch ──
  const rec = read("Remote/RemoteHost.Reconnect.cs");
  assert.match(rec, /DisplaySettleMs = 1500/);
  const onChanged = rec.slice(rec.indexOf("private void OnDisplayChanged"), rec.indexOf("internal const int DisplaySettleMs"));
  assert.doesNotMatch(onChanged, /SwitchMonitor/, "a DisplaySettingsChanged burst only restarts the timer");
  const settled = rec.slice(rec.indexOf("private void DisplaySettled"));
  assert.match(settled, /SwitchMonitor\(/);
  assert.match(settled, /if \(sw\.Active\) \{ displaySettle\?\.Start\(\); return; \}/, "a display change during a switch waits for it");

  // ── viewer: no "reconnecting" while the host page is swapped ──
  const viewer = read("Ui/remote-viewer.js");
  assert.match(viewer, /if \(m\.t === 'swap'\) swapState\(m\)/);
  assert.match(viewer, /hostGone = setTimeout\(\(\) => reconnect\(\), swapping\(\) \? SWAP_MS : 4000\)/);
  assert.match(viewer, /Couldn\\'t switch to Monitor ' \+ \(m\.failed \+ 1\)/);
  console.log("notifier remote monitor switch (1.8.4): ok");
})().catch(e => { console.error(e); process.exit(1); });
