// Run with: node tests/notifier-popup-live-snooze.test.cjs
// The chat card of a LIVE toast has an id the Notifier made up (no toast payload carries the request id), so Snooze /
// Mark as read on it must use the conversation's real inbox row (popup-chat.js rowId). The lookup actually runs.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const root = path.join(__dirname, "..");
const ui = path.join(root, "src/IPop.Notifier/Ui");
const read = p => fs.readFileSync(path.join(root, p), "utf8");
const win = { app: { esc: s => s } };
vm.runInNewContext(fs.readFileSync(path.join(ui, "popup-chat.js"), "utf8"), { window: win, Date, Math, Number, Promise, setInterval, clearInterval });
const C = win.popupChat;

const ROOM = "11111111-2222-4333-8444-555555555555";
const live = { id: "made-up", synthetic: true, eventType: "chat.message", targetUrl: `/chat/${ROOM}` };
const row = (id, eventType = "chat.message", targetUrl = `/chat/${ROOM}`) => ({ id, eventType, targetUrl });

function fakeApi(rows, { down = false } = {}) {
  const calls = [];
  const api = async (method, p) => {
    calls.push(`${method} ${p}`);
    if (down) return { ok: false, status: 0, json: null };
    const status = /status=(\w+)/.exec(p)?.[1];
    return { ok: true, status: 200, json: { items: rows[status] || [] } };
  };
  return { api, calls };
}

(async () => {
  // A real notification (Inbox, gateway): its own id, nothing is asked.
  let f = fakeApi({});
  assert.equal(await C.rowId(f.api, { ...live, id: "real", synthetic: false }), "real");
  assert.equal(f.calls.length, 0);

  // Live toast: the unread row of the same kind and conversation (not a mention of it, not another room).
  f = fakeApi({ unread: [row("other-room", "chat.message", "/chat/99999999-2222-4333-8444-555555555555"),
    row("mention", "chat.mention", `/chat/${ROOM}?jump=x`), row("mine")] });
  assert.equal(await C.rowId(f.api, live), "mine");
  assert.equal(f.calls.length, 1);

  // An emergency card takes the newest emergency row, not the conversation's history row.
  f = fakeApi({ unread: [row("history"), row("newest", "chat.emergency"), row("older", "chat.emergency")] });
  assert.equal(await C.rowId(f.api, { ...live, eventType: "chat.emergency" }), "newest");

  // Snoozed earlier and a new message came in: the row is still hidden as snoozed.
  f = fakeApi({ unread: [], snoozed: [row("asleep")] });
  assert.equal(await C.rowId(f.api, live), "asleep");

  // No row, or iPop unreachable: nothing to act on (the page then says it couldn't).
  assert.equal(await C.rowId(fakeApi({}).api, live), null);
  assert.equal(await C.rowId(fakeApi({}, { down: true }).api, live), null);

  // The inbox query passes the app's API whitelist.
  const G = "[0-9a-fA-F-]{36}";
  const line = read("src/IPop.Notifier/Core/ApiBridge.cs").split("\n").find(l => l.includes("notifications/v1/inbox\\\\?"));
  const allowed = new RegExp(/R\(\$?"(.*)"\)\)/.exec(line)[1].replace(/\\\\/g, "\\").replace(/\{G\}/g, G));
  for (const c of f.calls) assert.ok(allowed.test(c.slice(4)), c);

  // ── Snooze on a chat popup: the room is muted 1 h (never shortening a longer mute), then its row is snoozed ──
  const chatApi = ({ mute = { ok: true, json: { success: true, applied: true } }, rows = { unread: [row("mine")] } } = {}) => {
    const sent = [];
    const api = async (method, p, body) => {
      sent.push({ method, path: p, body });
      if (p.endsWith("/mute")) return mute;
      if (method === "GET") return { ok: true, json: { items: rows[/status=(\w+)/.exec(p)[1]] || [] } };
      return { ok: true, json: {} };
    };
    return { api, sent, posts: () => sent.filter(c => c.method === "POST") };
  };
  const UNTIL = "2026-12-22T11:00:00.000Z";
  let c = chatApi();
  const fresh = await C.snoozeChat(c.api, live, ROOM, UNTIL);
  assert.equal(fresh.text, "Chat muted for 1 hour");
  assert.equal(fresh.again, true, "the card comes back when the hour is over");
  assert.deepEqual(JSON.parse(JSON.stringify(c.posts().map(x => [x.path, x.body]))), [
    [`api/chat/rooms/${ROOM}/mute`, { duration: "1h", extendOnly: true }],
    ["api/notifications/v1/notifications/mine/snooze", { until: UNTIL }]]);
  // A longer mute is kept: still a success, but the card must not come back while the room is still muted.
  c = chatApi({ mute: { ok: true, json: { success: true, applied: false } } });
  const kept = await C.snoozeChat(c.api, live, ROOM, UNTIL);
  assert.equal(kept.text, "Chat is already muted for longer");
  assert.equal(kept.again, false);
  assert.equal(c.posts().length, 2);
  // No row: the mute alone is the snooze.
  c = chatApi({ rows: {} });
  assert.ok(await C.snoozeChat(c.api, live, ROOM, UNTIL));
  assert.equal(c.posts().length, 1);
  // Not muted (403, 422, offline, success:false): a failure, and the row is not hidden on its own.
  for (const mute of [{ ok: false, status: 403 }, { ok: false, status: 422 }, { ok: false, status: 0 }, { ok: true, json: { success: false, error: "forbidden" } }]) {
    c = chatApi({ mute });
    assert.equal(await C.snoozeChat(c.api, live, ROOM, UNTIL), false);
    assert.equal(c.sent.length, 1);
  }
  assert.equal(C.roomOfUrl(`/chat/${ROOM}?jump=x`), ROOM);
  assert.ok(!C.roomOfUrl("/chat") && !C.roomOfUrl(`/mail?mailId=${ROOM}`));

  // The app lets the page call exactly that route: one room by its id, nothing longer.
  const muteLine = read("src/IPop.Notifier/Core/ApiBridge.cs").split("\n").find(l => l.includes('("POST"') && l.includes("/mute$"));
  const muteRoute = new RegExp(/R\(\$?"(.*)"\)\)/.exec(muteLine)[1].replace(/\{G\}/g, G));
  assert.ok(muteRoute.test(`api/chat/rooms/${ROOM}/mute`));
  for (const bad of ["api/chat/rooms/x/mute", `api/chat/rooms/${ROOM}/mute/x`, `x/api/chat/rooms/${ROOM}/mute`, `api/chat/rooms/${ROOM}/mute?x=1`, `api/chat/rooms/${ROOM}/archive`]) assert.ok(!muteRoute.test(bad), bad);

  // Wiring: the app flags the made-up id; the page resolves it before snooze / read and holds the card meanwhile.
  assert.match(read("src/IPop.Notifier/Windows/NotifierApp.cs"), /\{ Synthetic = true \}/);
  assert.match(read("src/IPop.Notifier/Core/Models.cs"), /public bool Synthetic \{ get; init; \}/);
  const popup = read("src/IPop.Notifier/Ui/popup.js");
  assert.ok(!/notifications\/\$\{N\.id\}\/(snooze|read)/.test(popup), "no snooze / read straight from the card's id");
  assert.match(popup, /const markRead = \(\) => onRow\('read'\)/);
  assert.match(popup, /await onRow\('snooze', \{ until \}\)/);
  assert.match(popup, /window\.popupChat\.snoozeChat\(api, n, room, until\)/);
  assert.match(popup, /filter\(o => !room \|\| o\.hour\)/, "a chat popup offers 1 hour only, picked by its mark, not its label");
  // The choices actually built: exactly one carries the mark, and it is the 1 hour one (also on a meeting reminder).
  const snoozeTimes = vm.runInNewContext(`(${/function snoozeTimes\(withFive\) \{[\s\S]*?\n  \}/.exec(popup.replace(/\r/g, ""))[0]})`, { Date });
  for (const withFive of [false, true]) {
    const marked = snoozeTimes(withFive).filter(o => o.hour);
    assert.equal(marked.length, 1);
    assert.ok(Math.abs(marked[0].at - Date.now() - 3600000) < 5000);
  }
  // Only the "snooze" action brings a card back (PopupManager.SnoozeAgain); a kept longer mute closes it as "done".
  assert.match(popup, /finish\(done\.text, done\.again === false \? 'done' : 'snooze', until\)/);
  assert.match(read("src/IPop.Notifier/Windows/PopupManager.cs"), /if \(action == "snooze"\) SnoozeAgain\(w\.Notice, until\);/);
  assert.match(popup, /held\.hold\('menu'\)/);

  console.log("notifier popup live snooze: ok");
})().catch(e => { console.error(e); process.exit(1); });
