// Run with: node tests/notifier-popup-chat.test.cjs
// Notifier chat popup (BIGIS #162, src/IPop.Notifier/Ui/popup-chat.js): only unread messages from other people (max 3 +
// "+N more unread messages"), reading syncs the chat itself (POST api/chat/rooms/{id}/read), the "+N other chats" strip,
// auto-hide with pause, the ApiBridge whitelist and the "chatRead" wiring. The loader and the countdown actually run.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const root = path.join(__dirname, "..");
const ui = path.join(root, "src/IPop.Notifier/Ui");
const read = p => fs.readFileSync(p, "utf8");
const esc = s => String(s ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
const win = { app: { esc } };
vm.runInNewContext(read(path.join(ui, "who.js")), { window: win }); // popup.html loads it right after bridge.js
// The real reply sender (bridge.js, with just enough browser around it).
const bridgeJs = {};
vm.runInNewContext(read(path.join(ui, "bridge.js")), { window: bridgeJs, document: { addEventListener() {}, documentElement: {} }, MutationObserver: class { observe() {} }, IC: () => "", crypto: { randomUUID: () => "u" } });
vm.runInNewContext(read(path.join(ui, "popup-chat.js")), {
  window: win, IC: n => `[${n}]`, timeShort: iso => String(iso).slice(11, 16), app: { plainChat: s => String(s ?? ""), chatReply: bridgeJs.app.chatReply }, crypto: { randomUUID: () => "u" },
  document: { body: { contains: () => true } }, Date, Math, Number, Promise, setInterval, clearInterval,
});
const C = win.popupChat;

const ROOM = "11111111-2222-4333-8444-555555555555";
const OTHER = "99999999-2222-4333-8444-555555555555";
const ME = "0001";
let n = 0;
const msg = (nik, name, text, extra = {}) => ({ id: "m" + ++n, senderNik: nik, senderName: name, type: "text", content: text, createdAt: `2026-12-17T09:${String(10 + n).padStart(2, "0")}:00Z`, isDeleted: false, attachments: [], ...extra });

// ── pick: who and how many ──
{
  const items = [msg("0002", "Budi", "old, already read"), msg(ME, "Me", "thanks Budi"), msg("0003", "Rina", "q1"), msg("0004", "Dimas", "q2"), msg("0003", "Rina", "q3"),
    msg("0004", "Dimas", "q4"), msg("0003", "Rina", "q5")];
  const p = C.pick(items, ME, 5);
  assert.deepEqual(p.shown.map(x => x.content), ["q3", "q4", "q5"], "newest 3 unread, oldest first");
  assert.equal(p.total, 5);
  assert.equal(p.more, 2);
  assert.ok(!p.shown.some(x => x.senderNik === ME), "never my own message");
  // Unread count = what the room list says: older messages that were read are never shown.
  assert.deepEqual(C.pick(items, ME, 1).shown.map(x => x.content), ["q5"]);
  assert.equal(C.pick(items, ME, 0).shown.length, 0, "everything read: nothing");
  assert.equal(C.pick(items, ME, 0).total, 0);
  // Fewer messages fetched than the unread count: the total still says how many are unread.
  const few = C.pick(items.slice(-2), ME, 9);
  assert.equal(few.total, 9); assert.equal(few.more, 7);
  // Deleted / system / thread replies never show; a deleted unread one does not count towards "+N more".
  const odd = [msg("0003", "Rina", "a"), msg("0003", "Rina", "gone", { isDeleted: true }), msg("0003", "Rina", "sys", { type: "system" }), msg("0003", "Rina", "thread", { threadParentId: "x" }), msg("0003", "Rina", "b")];
  const q = C.pick(odd, ME, 3); // the room list counted a, gone, b (thread + system don't count)
  assert.deepEqual(q.shown.map(x => x.content), ["a", "b"]);
  assert.equal(q.total, 2);
  // NIK compare ignores case.
  assert.equal(C.pick([msg("abc1", "X", "mine")], "ABC1", 1).shown.length, 0);
  // No unread count known: what others wrote after my last own message.
  const unk = C.pick(items, ME, undefined);
  assert.deepEqual(unk.shown.map(x => x.content), ["q3", "q4", "q5"]);
  assert.equal(unk.total, 5);
}

// ── NIK hidden by the server (office rule): my own messages are told apart by user id ──
{
  const UID = "aaaaaaaa-0000-4000-8000-000000000001";
  const by = (id, nik, name, text) => msg(nik, name, text, { senderId: id });
  const me = { nik: ME, userId: UID };
  // Everybody's NIK blank, even mine: only the ids tell my messages apart (two blank NIKs are not the same person).
  const hidden = [by("bbbbbbbb-0000-4000-8000-000000000002", "", "Budi", "hi"), by(UID, "", "Me", "thanks"), by("cccccccc-0000-4000-8000-000000000003", "", "Rina", "q1"), by("bbbbbbbb-0000-4000-8000-000000000002", "", "Budi", "q2")];
  assert.deepEqual(C.pick(hidden, me, 2).shown.map(x => x.content), ["q1", "q2"]);
  assert.deepEqual(C.pick(hidden, me, undefined).shown.map(x => x.content), ["q1", "q2"], "after my last own message");
  assert.ok(!C.pick(hidden, me, 3).shown.some(x => x.content === "thanks"), "never my own message");
  // Only my own NIK is sent (Mail:HideNik rule): still fine, with or without ids.
  const own = [by("bbbbbbbb-0000-4000-8000-000000000002", "", "Budi", "a"), by(UID, ME, "Me", "mine"), by("cccccccc-0000-4000-8000-000000000003", "", "Rina", "b")];
  assert.deepEqual(C.pick(own, me, 2).shown.map(x => x.content), ["a", "b"]);
  assert.deepEqual(C.pick(own.map(x => ({ ...x, senderId: undefined })), ME, 2).shown.map(x => x.content), ["a", "b"], "older server without ids: NIK");
  // Ids win over a NIK that disagrees (a reused / blank NIK never makes someone else "me").
  assert.equal(C.pick([by("cccccccc-0000-4000-8000-000000000003", ME, "Rina", "x")], me, 1).shown.length, 1);
  // My own id unknown yet (token not read) and the NIKs blanked: nothing is mine, nothing is lost.
  assert.equal(C.pick(hidden, { nik: ME }, 4).shown.length, 3);
}

// ── the loader, against a fake iPop API ──
function ctxFor({ items, unread, listOk = true, targetUrl = `/chat/${ROOM}`, eventType = "chat.message", readStatus = 204, manual = false, tier = "act", uid }) {
  const calls = [];
  const api = async (method, p, body) => {
    calls.push({ method, path: p, body });
    if (method === "GET" && p.startsWith(`api/chat/rooms/${ROOM}/messages`)) return { ok: true, status: 200, json: { items } };
    if (method === "GET" && p.startsWith("api/chat/rooms?tab=direct")) return listOk ? { ok: true, status: 200, json: { items: [{ id: ROOM, unreadCount: unread, name: "IT Operations" }, { id: OTHER, unreadCount: 2, name: "Finance Team" }] } } : { ok: false, status: 500, json: null };
    if (method === "GET" && p.startsWith("api/chat/rooms?tab=groups")) return listOk ? { ok: true, status: 200, json: { items: [] } } : { ok: false, status: 500, json: null };
    if (method === "POST" && p === `api/chat/rooms/${ROOM}/read`) return { ok: readStatus < 400, status: readStatus, json: null };
    return { ok: true, status: 200, json: {} };
  };
  const view = { tools: [], chips: [], fa: {} };
  const noop = () => { };
  const closed = [];
  const ctx = { N: { id: "n1", module: "chat", eventType, tier, leader: null, title: "IT Operations", targetUrl }, view, NIK: ME, UID: uid, ME: "Me", api,
    id: re => targetUrl.match(re)?.[1], G: "([0-9a-fA-F-]{36})", openIPop: u => calls.push({ opened: u }), openTool: l => ({ label: l, run: noop }),
    readTool: { label: "Mark as read", run: noop }, snoozeTool: () => ({ label: "Snooze", run: noop }), closeOut: a => closed.push(a), finish: noop,
    saveRead: async (b, fn) => { const r = await fn(); return [].concat(r).every(x => x && x.ok); }, departmentOf: async () => null, manual };
  return { ctx, view, calls, closed };
}

(async () => {
  const items = [msg("0002", "Budi", "old, already read"), msg(ME, "Me", "thanks Budi"), msg("0003", "Rina", "q1"), msg("0004", "Dimas", "q2"), msg("0003", "Rina", "q3"),
    msg("0004", "Dimas", "q4"), msg("0003", "Rina", "q5")];

  // 5 unread: three newest from others, "+2 more unread messages", the chip number, no "You", no already-read history.
  let t = ctxFor({ items, unread: 5 });
  await C.make(t.ctx)();
  assert.equal((t.view.body.match(/class="msg-it/g) || []).length, 3);
  assert.match(t.view.body, /\+2 more unread messages/);
  assert.match(t.view.body, /Unread only/);
  assert.ok(!/You/.test(t.view.body) && !/thanks Budi/.test(t.view.body) && !/already read/.test(t.view.body), "no You, no old history");
  assert.ok(/q3/.test(t.view.body) && /q5/.test(t.view.body) && !/q1/.test(t.view.body));
  assert.equal(t.view.unread, 5);
  assert.equal(t.view.who.name, "Rina", "the card names the latest sender");
  assert.ok(!t.view.dismiss);

  // 2 unread: exactly two lines, no "+N more".
  t = ctxFor({ items, unread: 2 });
  await C.make(t.ctx)();
  assert.equal((t.view.body.match(/class="msg-it/g) || []).length, 2);
  assert.ok(!/more unread/.test(t.view.body));
  assert.match(t.view.body, /<p>q4<\/p>/); assert.match(t.view.body, /<p>q5<\/p>/);

  // 4 unread: "+1 more unread message" (singular).
  t = ctxFor({ items, unread: 4 });
  await C.make(t.ctx)();
  assert.match(t.view.body, /\+1 more unread message</);

  // Already read elsewhere: the card dismisses itself (an emergency never does).
  t = ctxFor({ items, unread: 0 });
  await C.make(t.ctx)();
  assert.equal(t.view.dismiss, true);
  t = ctxFor({ items, unread: 0, eventType: "chat.emergency" });
  await C.make(t.ctx)();
  assert.ok(!t.view.dismiss);

  // ── opened by hand (Notifications panel / Inbox): the last messages, read or not, every button, never dismissed ──
  // Regression (1.9.1): clicking an already-read chat notification opened a faded window with one message and no buttons that
  // closed itself, because the automatic rules (unread === 0 → dismiss) ran for a window the person asked for.
  t = ctxFor({ items, unread: 0, manual: true });
  await C.make(t.ctx)();
  assert.ok(!t.view.dismiss, "a manual open is never dismissed because the room is already read");
  assert.equal((t.view.body.match(/class="msg-it/g) || []).length, 3, "the last 3 messages, read ones included");
  assert.ok(/q3/.test(t.view.body) && /q4/.test(t.view.body) && /q5/.test(t.view.body) && !/q1/.test(t.view.body));
  assert.ok(!/more unread|Unread only/.test(t.view.body), "no unread-only footer");
  assert.ok(!t.view.unread, "no unread chip when everything is read");
  assert.equal(t.view.who.name, "Rina");
  assert.deepEqual([...t.view.tools.map(x => x.label.replace(/^\[[\w-]+\]/, ""))], ["Reply", "Open chat", "Mark as read", "Snooze"], "all buttons, Snooze too");
  assert.ok(typeof t.view.send === "function" && t.view.reply, "inline reply is there");
  // Both sides show; my own messages say "You" (accurate), the others their name.
  t = ctxFor({ items, unread: 0, manual: true, eventType: "chat.message" });
  const mixed = [msg("0003", "Rina", "hello"), msg(ME, "Me", "hi Rina"), msg("0003", "Rina", "thanks")];
  t = ctxFor({ items: mixed, unread: 0, manual: true });
  await C.make(t.ctx)();
  assert.match(t.view.body, /<b>You<\/b>/); assert.match(t.view.body, /msg-it sel me/); assert.match(t.view.body, /<b>Rina<\/b>/);
  // Unread ones still count in the chip; older history stays out; no unread count at all (room list down) still works.
  t = ctxFor({ items, unread: 2, manual: true });
  await C.make(t.ctx)();
  assert.equal(t.view.unread, 2); assert.ok(!t.view.dismiss);
  t = ctxFor({ items, unread: 5, listOk: false, manual: true });
  await C.make(t.ctx)();
  assert.ok(!t.view.dismiss); assert.equal((t.view.body.match(/class="msg-it/g) || []).length, 3);
  // NIK hidden by the server: the loader still tells my messages (by user id) from other people's, in both modes.
  const UID2 = "aaaaaaaa-0000-4000-8000-000000000001", RINA = "cccccccc-0000-4000-8000-000000000003";
  const blind = [msg("", "Rina", "hello", { senderId: RINA }), msg("", "Me", "hi Rina", { senderId: UID2 }), msg("", "Rina", "thanks", { senderId: RINA })];
  t = ctxFor({ items: blind, unread: 0, manual: true, uid: UID2 });
  await C.make(t.ctx)();
  assert.equal((t.view.body.match(/msg-it sel me/g) || []).length, 1, "only my own message says You");
  assert.equal(t.view.who.name, "Rina");
  t = ctxFor({ items: blind, unread: 1, uid: UID2 });
  await C.make(t.ctx)();
  assert.deepEqual([...t.view.body.matchAll(/<p>(.*?)<\/p>/g)].map(m => m[1]), ["thanks"], "the automatic card lists only what others wrote");
  // An emergency opened by hand behaves the same; an empty room keeps the notice's own text and the buttons.
  t = ctxFor({ items: [], unread: 0, manual: true });
  await C.make(t.ctx)();
  assert.ok(!t.view.dismiss && t.view.tools.length === 4 && t.view.body === undefined);
  // The automatic card is unchanged by all this: an act-tier card has Snooze, others do not; unread 0 still dismisses.
  t = ctxFor({ items, unread: 0 });
  await C.make(t.ctx)();
  assert.equal(t.view.dismiss, true);
  assert.equal(t.view.tools.length, 4);
  t = ctxFor({ items, unread: 3, tier: "msg" });
  await C.make(t.ctx)();
  assert.equal(t.view.tools.length, 3, "automatic non-act card has no Snooze");
  // pickLast: newest 3, oldest first, no deleted / system / thread.
  assert.deepEqual([...C.pickLast([msg("0003", "R", "a"), msg("0003", "R", "gone", { isDeleted: true }), msg("0003", "R", "sys", { type: "system" }), msg("0003", "R", "th", { threadParentId: "x" }), msg("0003", "R", "b"), msg(ME, "Me", "c"), msg("0003", "R", "d")]).map(x => x.content)], ["b", "c", "d"]);

  // Room list unreachable: unknown unread count → still only what others wrote after my last message, never dismissed.
  t = ctxFor({ items, unread: 5, listOk: false });
  await C.make(t.ctx)();
  assert.ok(!t.view.dismiss);
  assert.equal((t.view.body.match(/class="msg-it/g) || []).length, 3);

  // Message text is escaped (a chat is other people's text).
  t = ctxFor({ items: [msg("0003", "<b>Rina</b>", "<img src=x onerror=alert(1)>")], unread: 1 });
  await C.make(t.ctx)();
  assert.ok(!/<img src=x/.test(t.view.body) && /&lt;img/.test(t.view.body));

  // ── reading: which calls go out ──
  const reads = calls => ({ target: calls.filter(c => c.path === "api/notifications/v1/read-by-target"), room: calls.filter(c => c.path === `api/chat/rooms/${ROOM}/read`) });
  t = ctxFor({ items, unread: 5 });
  await C.make(t.ctx)();
  const markBtn = t.view.tools.find(x => /Mark as read/.test(x.label));
  const before = t.calls.length;
  await markBtn.run({});
  let r = reads(t.calls.slice(before));
  assert.equal(r.target.length, 1); assert.deepEqual({ ...r.target[0].body }, { kind: "chat", id: ROOM });
  assert.equal(r.room.length, 1, "Mark as read also moves the chat's read position");
  assert.equal(r.room[0].method, "POST");

  // Open chat: the notification is cleared, the chat's own read position is left to the web page (it reads when visible).
  t = ctxFor({ items, unread: 5 });
  await C.make(t.ctx)();
  const b2 = t.calls.length;
  await t.view.tools.find(x => /Open chat/.test(x.label)).run();
  r = reads(t.calls.slice(b2));
  assert.equal(r.target.length, 1); assert.equal(r.room.length, 0, "Open chat does not mark the chat read here");
  assert.ok(t.calls.some(c => c.opened === `/chat/${ROOM}`));
  assert.deepEqual(t.closed, ["open"]);

  // Reply: sent, then both reads.
  t = ctxFor({ items, unread: 5 });
  await C.make(t.ctx)();
  const b3 = t.calls.length;
  assert.equal(await t.view.send("siap"), null);
  assert.ok(t.calls.slice(b3).some(c => c.path === `api/chat/rooms/${ROOM}/messages` && c.body.content === "siap"));
  // The reply quotes the newest message from someone else, never one of my own (spec stage 3: replyToId).
  const sentBody = calls => calls.find(c => c.method === "POST" && c.path === `api/chat/rooms/${ROOM}/messages`).body;
  const newest = [...items].reverse().find(x => x.senderNik !== ME);
  assert.equal(sentBody(t.calls.slice(b3)).replyToId, newest.id);
  t = ctxFor({ items: [msg("0003", "Rina", "question"), msg(ME, "Me", "my later note")], unread: 1 });
  await C.make(t.ctx)();
  await t.view.send("ok");
  assert.equal(sentBody(t.calls).replyToId, `m${n - 1}`, "Rina's question, not my own note");
  t = ctxFor({ items: [msg(ME, "Me", "only mine")], unread: 0, manual: true });
  await C.make(t.ctx)();
  await t.view.send("again");
  assert.ok(!("replyToId" in sentBody(t.calls)), "nothing from others: a plain message");
  // The quoted message was deleted while the window was open (404): the words go without the quote, not lost.
  for (const [status, posts] of [[404, 2], [403, 1], [429, 1]]) {
    t = ctxFor({ items, unread: 5 });
    await C.make(t.ctx)();
    const sent = [];
    const answer = async (method, p, body) => { sent.push(body); return "replyToId" in body ? { ok: false, status, json: { message: "no" } } : { ok: true, status: 200, json: {} }; };
    const res = await bridgeJs.app.chatReply(answer, ROOM, "still there?", newest.id);
    assert.equal(sent.length, posts, `status ${status}`);
    assert.equal(res.ok, posts === 2);
    if (posts === 2) { assert.ok(!("replyToId" in sent[1])); assert.equal(sent[1].content, "still there?"); assert.equal(sent[1].idempotencyKey, sent[0].idempotencyKey); }
  }
  t = ctxFor({ items, unread: 5 });
  await C.make(t.ctx)();
  await t.view.send("siap");
  r = reads(t.calls);
  assert.equal(r.target.length, 1); assert.equal(r.room.length, 1);

  // A room I'm no longer in (403) is not a failure of Mark as read.
  t = ctxFor({ items, unread: 5, readStatus: 403 });
  await C.make(t.ctx)();
  assert.equal(await t.view.tools.find(x => /Mark as read/.test(x.label)).run({}), true, "403 on the chat is not a failure");
  assert.deepEqual((await C.readRoom(t.ctx.api, ROOM, true)).map(x => x.ok), [true, true]);

  // ── "+N other chats" ──
  const others = [
    { url: `/chat/${OTHER}`, title: "Finance Team", body: "Nadia: Q4 sheet <ready>", at: "2026-12-17T09:47:00Z" },
    { url: "/chat/aaaaaaaa-2222-4333-8444-555555555555", title: "Logistics Hub", body: "Hendra: cleared customs", at: "2026-12-17T09:43:00Z" },
  ];
  const html = C.stripHtml(others, new Map([[OTHER, { unreadCount: 3, name: "Finance Team" }]]));
  assert.match(html, /\+2 other chats/);
  assert.match(html, /Finance Team, Logistics Hub/);
  assert.match(html, /3 unread/);
  assert.match(html, /data-oth-open/); assert.match(html, /data-oth-read/);
  assert.match(html, /Q4 sheet &lt;ready&gt;/, "escaped");
  assert.match(C.stripHtml(others.slice(0, 1), null), /\+1 other chat</);
  // An emergency folded behind the card is marked, so it is not mistaken for an ordinary chat.
  const urgentHtml = C.stripHtml([{ ...others[0], emergency: true }, others[1]], null);
  assert.match(urgentHtml, /1 emergency/); assert.match(urgentHtml, /oth-bar urgent/); assert.match(urgentHtml, /Emergency<\/em>/);
  assert.ok(!/urgent|oth-em/.test(C.stripHtml(others, null)), "no marker without an emergency");
  assert.equal(C.stripHtml([], null), "");

  // ── auto-hide: ~8 s, paused while held ──
  const clock = { t: 0, fns: [] };
  const timers = { setInterval: f => { clock.fns.push(f); return clock.fns.length; }, clearInterval: () => { clock.fns = []; }, now: () => clock.t };
  const advance = ms => { for (let i = 0; i < ms / 100; i++) { clock.t += 100; clock.fns.slice().forEach(f => f()); } };
  let expired = 0, ticks = [];
  let ah = C.autoHide({ ms: 8000, onExpire: () => expired++, onTick: (l, h) => ticks.push([l, h]), timers });
  advance(7900);
  assert.equal(expired, 0, "not yet at 7.9 s");
  advance(100);
  assert.equal(expired, 1, "closes after 8 s");
  advance(2000);
  assert.equal(expired, 1, "only once");

  clock.t = 0; clock.fns = []; expired = 0;
  ah = C.autoHide({ ms: 8000, onExpire: () => expired++, timers });
  advance(3000);
  ah.hold("hover");
  advance(60000);
  assert.equal(expired, 0, "hover pauses it");
  assert.ok(Math.abs(ah.left() - 5000) <= 100, "and keeps what was left: " + ah.left());
  assert.equal(ah.holds().join(","), "hover");
  ah.release("hover");
  advance(4800); assert.equal(expired, 0);
  advance(300); assert.equal(expired, 1, "resumes with the 5 s that were left");

  clock.t = 0; clock.fns = []; expired = 0;
  ah = C.autoHide({ ms: 8000, onExpire: () => expired++, timers });
  advance(5000);
  ah.hold("reply"); ah.hold("hover");
  advance(30000);
  ah.release("hover");
  advance(30000);
  assert.equal(expired, 0, "still replying: still held although the mouse left");
  ah.release("reply", true); // left the reply: the full time again
  advance(7800); assert.equal(expired, 0);
  advance(300); assert.equal(expired, 1);

  clock.t = 0; clock.fns = []; expired = 0;
  ah = C.autoHide({ ms: 8000, onExpire: () => expired++, timers });
  ah.stop(); advance(20000);
  assert.equal(expired, 0, "stopped (maximised / new message) never fires");

  // ── a card drawn again: holds follow the NEW card, not the old one ──
  const fakeBox = ({ hover = false, replying = false } = {}) => ({ insertAdjacentHTML() { }, querySelector: () => null, addEventListener() { }, matches: q => q === ":hover" && hover,
    classList: { contains: c => c === "replying" && replying } });
  clock.t = 0; clock.fns = []; expired = 0;
  ah = C.autoHide({ ms: 8000, onExpire: () => expired++, timers });
  C.bindAutoHide(ah, fakeBox({ hover: true }), 8000);           // first draw, mouse over the card
  assert.equal(ah.holds().join(","), "hover");
  advance(20000); assert.equal(expired, 0);
  C.bindAutoHide(ah, fakeBox(), 8000);                           // redrawn (theme / loaded) with the mouse elsewhere: no mouseleave ever came
  assert.equal(ah.holds().length, 0, "stale hover released");
  advance(8100); assert.equal(expired, 1, "the new card closes by itself");

  clock.t = 0; clock.fns = []; expired = 0;
  ah = C.autoHide({ ms: 8000, onExpire: () => expired++, timers });
  C.bindAutoHide(ah, fakeBox({ replying: true }), 8000);
  assert.equal(ah.holds().join(","), "reply");
  C.bindAutoHide(ah, fakeBox({ hover: true, replying: true }), 8000);
  assert.equal(ah.holds().sort().join(","), "hover,reply", "both kept while both are true");
  C.bindAutoHide(ah, fakeBox({ hover: true }), 8000);            // the reply was cancelled before the redraw
  assert.equal(ah.holds().join(","), "hover");
  ah.stop();

  // ── the room lists are cached for a few seconds, but a loader always asks fresh ──
  let listCalls = 0, failing = false;
  const countApi = async (m, p) => { listCalls++; return failing ? { ok: false, status: 500, json: null } : { ok: true, status: 200, json: { items: [{ id: ROOM, unreadCount: 1 }] } }; };
  await C.roomMap(countApi);                  // fresh (loader): 2 calls (direct + groups)
  assert.equal(listCalls, 2);
  await C.roomMap(countApi, 4000);            // the strip right after: from the cache
  await C.roomMap(countApi, 4000);
  assert.equal(listCalls, 2, "strip reuses the loader's answer");
  await C.roomMap(countApi);                  // a new message: a fresh unread count again
  assert.equal(listCalls, 4);
  failing = true; await C.roomMap(countApi);  // a failed answer is never kept
  failing = false; const before2 = listCalls;
  assert.equal((await C.roomMap(countApi, 4000)).get(ROOM).unreadCount, 1);
  assert.equal(listCalls, before2 + 2, "after a failure the next caller asks again");

  // ── the surrounding files: whitelist, wiring ──
  const bridge = read(path.join(root, "src/IPop.Notifier/Core/ApiBridge.cs"));
  const G = "[0-9a-fA-F-]{36}";
  const route = (method, needle) => {
    const line = bridge.split("\n").find(l => l.includes(`("${method}"`) && l.includes(needle));
    assert.ok(line, `ApiBridge has ${method} ${needle}`);
    const src = /R\(\$?"(.*)"\)\)/.exec(line)[1].replace(/\\\\/g, "\\").replace(/\{G\}/g, G);
    return new RegExp(src);
  };
  const readRoute = route("POST", "/read$");
  assert.ok(readRoute.test(`api/chat/rooms/${ROOM}/read`));
  assert.ok(!readRoute.test("api/chat/rooms/not-a-guid/read") && !readRoute.test(`api/chat/rooms/${ROOM}/read/extra`));
  const listRoute = route("GET", "rooms\\\\?tab=");
  assert.ok(listRoute.test("api/chat/rooms?tab=direct&page=1&pageSize=100") && listRoute.test("api/chat/rooms?tab=groups&page=1&pageSize=100"));
  assert.ok(!listRoute.test("api/chat/rooms?tab=archived&page=1&pageSize=100") && !listRoute.test("api/chat/rooms?tab=direct&page=1&pageSize=100&x=1"));

  const feed = read(path.join(root, "src/IPop.Notifier/Core/Feed.cs"));
  const pm = read(path.join(root, "src/IPop.Notifier/Windows/PopupManager.cs"));
  assert.ok(!/Open\(waiting\.Dequeue\(\)/.test(pm), "queued chats go through OpenWaiting (tracked chat card)");
  assert.match(read(path.join(root, "src/IPop.Notifier/Windows/PopupManager.Chat.cs")), /Open\(n, s with \{ Style = "stack" \}, minimized: false, chat: true\)/);
  assert.match(read(path.join(root, "src/IPop.Notifier/Windows/PopupManager.Chat.cs")), /if \(chatCard is \{ IsDisposed: false \} card\) \{ ApplyToCard\(card, n\); return; \}/, "a queued chat follows the live priority rules");
  assert.match(feed, /hub\.On<System\.Text\.Json\.JsonElement>\(ChatReadEvent\.Name/);
  assert.match(read(path.join(root, "src/IPop.Notifier/Core/ChatReadEvent.cs")), /Name = "chatRead"/);
  assert.match(read(path.join(root, "src/IPop.Notifier/Windows/NotifierApp.cs")), /feed\.ChatRead \+= room => Post\(.*popups\.ChatRead\(room\); Toasts\.RemoveChat\(room\)/);

  const popup = read(path.join(ui, "popup.js"));
  assert.match(popup, /if \(view\.dismiss && !MANUAL\) return closeOut\('read'\)/, "a manual window is never dismissed by the page");
  assert.match(popup, /MANUAL = !!m\.manual/); assert.match(popup, /if \(!AUTOHIDE \|\| MANUAL \|\|/, "a manual window never starts the auto-hide countdown");
  assert.match(popup, /departmentOf, saveRead, manual: MANUAL \}\)/, "the loaders know it was opened by hand");
  const pmChat = read(path.join(root, "src/IPop.Notifier/Windows/PopupManager.Chat.cs"));
  assert.match(pm, /Open\(n, s with \{ Style = "windows" \}, minimized: false, manual: true\)/, "the Inbox/panel click opens a manual window");
  assert.match(pm, /same\.MakeManual\(\)/, "an automatic card of that room that is up becomes manual");
  assert.match(pmChat, /chats\.Incoming\(n, card\.Replying \|\| card\.Manual\)/, "a manual card is not replaced by another chat");
  assert.match(pmChat, /!w\.Replying && !w\.Manual\)/, "chatRead does not close a manual window");
  // A new message of a room that already has a window of its own (opened by hand, not the tracked card) refreshes that window;
  // it never reaches ApplyToCard, which would replace another room's card and show this room twice.
  assert.match(pmChat, /private NoticeWindow\? OtherWindowOfRoom\(Notice n\)/);
  assert.match(pmChat, /w != chatCard && w\.Notice\.Module == "chat" && w\.Notice\.TargetUrl == url/);
  const showChat = pmChat.slice(pmChat.indexOf("public void ShowChat"), pmChat.indexOf("private NoticeWindow? OtherWindowOfRoom"));
  assert.ok(showChat.indexOf("OtherWindowOfRoom(n)") > 0 && showChat.indexOf("OtherWindowOfRoom(n)") < showChat.indexOf("ApplyToCard(card, n)"), "ShowChat checks the room's own window before the card");
  const waiting = pmChat.slice(pmChat.indexOf("private void OpenWaiting"), pmChat.indexOf("/// Called by Open for a chat card"));
  assert.ok(waiting.indexOf("OtherWindowOfRoom(n)") > 0 && waiting.indexOf("OtherWindowOfRoom(n)") < waiting.indexOf("ApplyToCard(card, n)"), "a queued chat does too");
  assert.match(read(path.join(root, "src/IPop.Notifier/Windows/NoticeWindow.cs")), /MakeManual\(\) \{ Manual = true; AutoHideMs = 0; \}\r?\n\s*\/\/\/ The person is typing/, "Replying keeps its own doc comment");
  const nw = read(path.join(root, "src/IPop.Notifier/Windows/NoticeWindow.cs"));
  assert.match(nw, /manual = Manual,/); assert.match(nw, /AutoHideMs = Manual \? 0 : ms/);
  assert.match(popup, /onExpire: \(\) => closeOut\(\)/);
  assert.match(popup, /post\(\{ type: 'replying', on: true \}\)/);
  const html2 = read(path.join(ui, "popup.html"));
  assert.ok(html2.indexOf("popup-chat.js") > 0 && html2.indexOf("popup-chat.js") < html2.indexOf("popup-loaders.js"), "popup-chat.js loads before the loaders");
  assert.match(html2, /popup-chat\.css/);
  assert.ok(html2.indexOf("who.js") > html2.indexOf("bridge.js") && html2.indexOf("who.js") < html2.indexOf("popup-full.js"), "who.js (own messages by user id) loads right after bridge.js");
  const inboxHtml = read(path.join(ui, "inbox.html"));
  assert.ok(inboxHtml.indexOf("who.js") > inboxHtml.indexOf("bridge.js") && inboxHtml.indexOf("who.js") < inboxHtml.indexOf("inbox.js"), "the Inbox loads who.js too");
  assert.match(popup, /UID = m\.userId/); assert.match(popup, /uid: UID/); assert.match(popup, /make\(\{ N, view, NIK, UID, ME,/);
  assert.match(nw, /userId = Api\.UserId,/);
  assert.match(read(path.join(root, "src/IPop.Notifier/Windows/NotifierApp.cs")), /nik = api\.Session\?\.Nik,\r?\n\s*userId = api\.UserId,/, "the Inbox gets my user id too");
  assert.match(read(path.join(root, "src/IPop.Notifier/Core/IPopClient.cs")), /TokenUser\.IdOf\(access\)/);
  for (const f of ["popup-chat.js", "popup.js", "popup-loaders.js", "inbox.js"]) assert.ok(read(path.join(ui, f)).split("\n").length <= 800, f + " stays under 800 lines");
  const inbox = read(path.join(ui, "inbox.js"));
  assert.match(inbox, /api\/chat\/rooms\/\$\{room\}\/read/);
  // The Inbox pane's reply quotes too: the newest message from someone else, the one it names in "to".
  assert.match(inbox, /const quoted = items\.filter\(x => !window\.who\.isMe\([^)]*\)\)\.slice\(-1\)\[0\];/);
  assert.match(inbox, /to: quoted\?\.senderName/);
  assert.match(inbox, /app\.chatReply\(api, room, text, quoted\?\.id\)/);

  console.log("notifier popup chat: ok");
})().catch(e => { console.error(e); process.exit(1); });
