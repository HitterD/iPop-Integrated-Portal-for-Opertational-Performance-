// Run with: node tests/notifier-meeting-join.test.cjs
// Meeting pop-ups (spec stage 3, Q45): the printed link carries no passcode while "Join now" opens the whole link; with
// Hide content the meeting is read only for how to join it.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const ui = f => fs.readFileSync(path.join(__dirname, "../src/IPop.Notifier/Ui", f), "utf8");
const bridge = { addEventListener() {} }; bridge.window = bridge;
vm.runInNewContext(ui("bridge.js"), { window: bridge, document: { addEventListener() {}, documentElement: {} }, MutationObserver: class { observe() {} }, IC: () => "" });
const win = { app: bridge.app, firstName: bridge.firstName };
vm.runInNewContext(ui("who.js"), { window: win });
vm.runInNewContext(ui("popup-full.js"), { window: win, app: bridge.app, URL, IC: n => n, initials: () => "", avatarColor: () => "" });
vm.runInNewContext(ui("popup-loaders.js"), { window: win, app: bridge.app, IC: n => n, document: {}, Date, Math, Number, Promise });
const F = win.popupFull, L = win.popupLoaders;

assert.equal(F.shownLink("https://zoom.us/j/93112233445?pwd=Qm9pbGVy"), "https://zoom.us/j/93112233445");
assert.equal(F.shownLink("https://ipop.santos.co.id/calls/j/123-456-789#p=482913"), "https://ipop.santos.co.id/calls/j/123-456-789");
assert.equal(F.shownLink("zoom.us/j/1?pwd=abc Passcode: hidden"), "zoom.us/j/1 Passcode: hidden");
assert.equal(F.shownLink("https://meet.example/x"), "https://meet.example/x");
assert.match(ui("popup-full.js"), /esc\(shownLink\(s\.link\)\)/, "the meeting view prints the masked link");

(async () => {
  const MID = "11111111-1111-1111-1111-111111111111", EID = "22222222-2222-2222-2222-222222222222";
  const data = { [`api/meetings/${MID}`]: { roomKey: null, link: "https://zoom.us/j/1?pwd=abc" },
    [`api/calendar/events/${EID}`]: { meetingId: MID, link: "https://example/event" } };
  const calls = [];
  const api = async (method, p) => { calls.push(p); return data[p] ? { ok: true, json: data[p] } : { ok: false, json: null }; };
  let to = await L.meetingOf(api, `/calls?tab=scheduled&meeting=${MID}`);
  assert.equal(to.link, "https://zoom.us/j/1?pwd=abc", "Join now keeps the passcode");
  to = await L.meetingOf(api, `/calendar?event=${EID}`);
  assert.equal(to.mt.link, data[`api/meetings/${MID}`].link, "a calendar event's meeting");
  to = await L.meetingOf(api, "/calls?tab=rooms&join=abc_1-2");
  assert.equal(to.key, "abc_1-2");
  to = await L.meetingOf(api, `/calls?meeting=${EID}`);
  assert.ok(!to.key && !to.link, "not found: no Join");

  // Join: an iPop room opens in iPop, a link opens as it is; then the notification is read.
  const run = async o => { const log = []; await L.joinNow({ ...o, openIPop: p => log.push(["ipop", p]), post: m => log.push(["post", m.url]), markRead: async () => log.push(["read"]), finish: () => log.push(["finish"]) })(); return log.map(x => x.join(" ")); };
  assert.deepEqual(await run({ key: "k1", link: "https://x?pwd=1" }), ["ipop /calls?tab=rooms&join=k1", "read", "finish"]);
  assert.deepEqual(await run({ link: "https://zoom.us/j/1?pwd=abc" }), ["post https://zoom.us/j/1?pwd=abc", "read", "finish"]);

  // Hidden pop-up: only the join is added; nothing of the meeting is put on screen.
  const popup = ui("popup.js"), at = popup.indexOf("if (N.module === 'calendar')"), branch = popup.slice(at, popup.indexOf("return;", at));
  assert.ok(at > popup.indexOf("if (N.hideContent && !MANUAL)") && at < popup.indexOf("window.popupLoaders.make"), "inside the hidden branch");
  assert.match(branch, /meetingOf\(api, N\.targetUrl\)/);
  assert.doesNotMatch(branch, /view\.(title|body|who|chips|src)\b/);
  console.log("notifier-meeting-join: ok");
})().catch(e => { console.error(e); process.exit(1); });

// Per-meeting join link (meeting invite contract, part 1): a room meeting with a known id opens that meeting.
(async () => {
  const MID = "33333333-3333-3333-3333-333333333333", EID = "44444444-4444-4444-4444-444444444444";
  const data = { [`api/meetings/${MID}`]: { id: MID, roomKey: "robusta" }, [`api/calendar/events/${EID}`]: { meetingId: MID, roomKey: "robusta" } };
  const api = async (method, p) => data[p] ? { ok: true, json: data[p] } : { ok: false, json: null };
  const opened = async to => { const log = []; await L.joinNow({ ...to, openIPop: p => log.push(p), post: m => log.push(m.url), markRead: async () => {}, finish() {} })(); return log[0]; };
  const own = `/calls?tab=scheduled&meeting=${MID}&join=1`;
  for (const url of [`/calls?tab=scheduled&meeting=${MID}`, own, `/calendar?event=${EID}`])
    assert.equal(await opened(await L.meetingOf(api, url)), own, url);
  // The reminder's link still joins that meeting when its details can't be read; never a room called "1".
  delete data[`api/meetings/${MID}`];
  assert.equal(await opened(await L.meetingOf(api, own)), own);
  // No meeting id: the old room link.
  assert.equal(await opened(await L.meetingOf(api, "/calls?tab=rooms&join=robusta")), "/calls?tab=rooms&join=robusta");
  console.log("notifier-meeting-join (per meeting): ok");
})().catch(e => { console.error(e); process.exit(1); });
