// Run with: node tests/notifier-chat-snippet.test.cjs
// Notifier chat text never shows a raw payload: a poll message is "[poll]{json}" whose Votes hold voter keys (NIKs in old rows),
// so the popup, the maximised popup, the Inbox list/reading pane and the "+N other chats" strip show "Poll: <question>" (or "Poll")
// like the Dashboard snippet. Runs the real bridge.js plainChat, the real chat loader and the real Inbox model.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const ui = path.join(__dirname, "../src/IPop.Notifier/Ui");
const read = p => fs.readFileSync(path.join(ui, p), "utf8");

// bridge.js with just enough browser around it to define window.app
const bridgeWin = {
  document: { addEventListener() { }, documentElement: { classList: { toggle() { }, contains: () => false } }, querySelector: () => null, querySelectorAll: () => [] },
  MutationObserver: class { observe() { } }, console, Date,
};
bridgeWin.window = bridgeWin; // bridge.js also uses IC()/app as bare globals
vm.runInNewContext(read("bridge.js"), bridgeWin);
const app = bridgeWin.app;
assert.equal(typeof app.plainChat, "function");
const esc = app.esc;

const NIK = "0001234";
const poll = (o, extra = "") => "[poll]" + JSON.stringify({ Question: "Lunch?", Options: ["Soto", "Bakso"], AllowMultiple: false, Votes: { 0: [NIK, "0004567"], 1: ["11111111-2222-4333-8444-555555555555"] }, ...o }) + extra;

// ── plainChat ──
assert.equal(app.plainChat(poll({})), "Poll: Lunch?");
assert.equal(app.plainChat(poll({ Question: "  Where   do\n we eat  " })), "Poll: Where do we eat");
assert.equal(app.plainChat(poll({ Question: "@[Budi](u:11111111-2222-4333-8444-555555555555) coming?" })), "Poll: @Budi coming?");
assert.equal(app.plainChat(poll({ Question: "x".repeat(300) })), "Poll: " + "x".repeat(100) + "…", "long question is cut");
for (const bad of [poll({ Question: undefined }), poll({ Question: 5 }), poll({ Question: null }), poll({ Question: "" }), poll({ Question: "   " }),
  "[poll]", "[poll]not json", '[poll]{"Question":"cut', "[poll]" + "[".repeat(100000), "[poll][1,2]", "[poll]null", '[poll]"Lunch?"']) {
  assert.equal(app.plainChat(bad), "Poll", "unreadable poll -> just Poll: " + bad.slice(0, 40));
}
for (const out of [app.plainChat(poll({})), app.plainChat(poll({ Question: undefined })), app.plainChat(poll({ Options: [NIK] }))]) {
  assert.ok(!out.includes(NIK) && !out.includes("{") && !out.includes("Votes") && !out.includes("[poll]"), "no NIK/JSON: " + out);
}
assert.equal(app.plainChat('[note]{"Id":"x","Title":"Plan","Excerpt":"secret"}'), "Shared a note");
assert.equal(app.plainChat("fluent:thumbs-up", "sticker"), "Sticker");
assert.equal(app.plainChat("custom:0123456789abcdef0123456789abcdef", "sticker"), "Sticker");
// ordinary text is unchanged (mention tokens still become @Name, nothing else is touched)
assert.equal(app.plainChat("Halo semua"), "Halo semua");
assert.equal(app.plainChat("a [poll] b"), "a [poll] b");
assert.equal(app.plainChat("Hi @[Budi](u:11111111-2222-4333-8444-555555555555)!", "text"), "Hi @Budi!");
assert.equal(app.plainChat("<b>x</b> & \"q\""), "<b>x</b> & \"q\"", "escaping stays the caller's job (esc)");
assert.equal(app.plainChat(null), "");
assert.equal(app.plainChat(undefined, "text"), "");
assert.equal(app.plainChat("(attachment)"), "(attachment)");

// ── Inbox list line (lineOf) ──
{
  const ctx = { app };
  globalThis.app = app; // inbox-model reads root.app at call time
  const m = require(path.join(ui, "inbox-model.js"));
  const ROOM = "11111111-1111-1111-1111-111111111111";
  const row = body => ({ id: "r", type: "chat", eventType: "chat.mention", title: "Mention in IT", body, targetUrl: `/chat/${ROOM}`, actorName: "Rina" });
  assert.equal(m.lineOf(row(poll({}))).text, "Poll: Lunch?");
  assert.equal(m.lineOf(row('[poll]{"Question":"cut off at 120 chars","Options":["a","b","c","d","e","f"')).text, "Poll");
  assert.equal(m.lineOf(row("📊 Poll")).text, "📊 Poll", "a server-made body is untouched");
  assert.equal(m.lineOf(row("Halo semua")).text, "Halo semua");
  assert.equal(m.lineOf({ ...row(poll({})), targetUrl: "/mail?mailId=x", type: "mail", eventType: "mail.new" }).text, poll({}).replace(/\s+/g, " ").trim(), "only chat rows are rewritten");
  delete globalThis.app;
  assert.equal(m.lineOf(row("Halo")).text, "Halo", "no app (node) -> plain text");
  void ctx;
}

// ── the chat popup card (real loader) ──
(async () => {
  const win = { app: { esc, plainChat: app.plainChat } };
  vm.runInNewContext(read("who.js"), { window: win });
  vm.runInNewContext(read("popup-chat.js"), {
    window: win, IC: n => `[${n}]`, timeShort: iso => String(iso).slice(11, 16), app: win.app, crypto: { randomUUID: () => "u" },
    document: { body: { contains: () => true } }, Date, Math, Number, Promise, setInterval, clearInterval,
  });
  const C = win.popupChat;
  const ROOM = "11111111-2222-4333-8444-555555555555";
  let n = 0;
  const msg = (nik, name, content, extra = {}) => ({ id: "m" + ++n, senderNik: nik, senderName: name, type: "text", content, createdAt: `2026-12-17T09:${String(10 + n).padStart(2, "0")}:00Z`, isDeleted: false, attachments: [], ...extra });
  const run = async (items, manual) => {
    const api = async (method, p) => {
      if (method === "GET" && p.startsWith(`api/chat/rooms/${ROOM}/messages`)) return { ok: true, status: 200, json: { items } };
      if (method === "GET" && p.startsWith("api/chat/rooms?tab=direct")) return { ok: true, status: 200, json: { items: [{ id: ROOM, unreadCount: items.length, name: "IT" }] } };
      if (method === "GET" && p.startsWith("api/chat/rooms?tab=groups")) return { ok: true, status: 200, json: { items: [] } };
      return { ok: true, status: 200, json: {} };
    };
    const view = { tools: [], chips: [], fa: {} }, noop = () => { };
    await C.make({ N: { id: "n1", module: "chat", eventType: "chat.message", tier: "act", leader: null, title: "IT", targetUrl: `/chat/${ROOM}` }, view, NIK: "0001", UID: undefined, ME: "Me", api,
      id: re => `/chat/${ROOM}`.match(re)?.[1], G: "([0-9a-fA-F-]{36})", openIPop: noop, openTool: l => ({ label: l, run: noop }), readTool: { label: "Mark as read", run: noop },
      snoozeTool: () => ({ label: "Snooze", run: noop }), closeOut: noop, finish: noop, saveRead: async (b, fn) => { await fn(); return true; }, departmentOf: async () => null, manual })();
    return view;
  };
  for (const manual of [false, true]) {
    const items = [msg("0003", "Rina", "halo <b>tim</b>"), msg("0003", "Rina", poll({})), msg("0004", "Dimas", poll({ Question: undefined }))];
    const v = await run(items, manual);
    assert.match((await run([msg("0004", "Dimas", "fluent:thumbs-up", { type: "sticker" })], manual)).body, /<p>Sticker<\/p>/);
    assert.match(v.body, /<p>Poll: Lunch\?<\/p>/, "poll shows its question");
    assert.match(v.body, /<p>Poll<\/p>/, "unreadable poll shows Poll");
    assert.match(v.body, /<p>halo &lt;b&gt;tim&lt;\/b&gt;<\/p>/, "plain text is unchanged and still escaped");
    for (const bad of [NIK, "0004567", "[poll]", "Votes", "Options", "{"]) assert.ok(!v.body.includes(bad), `no ${bad} in the popup (manual=${manual})`);
  }

  // "+N other chats" strip: a raw poll body is turned into a label there too
  const strip = C.drawOthers ? C : null;
  assert.ok(read("popup-chat.js").includes("app.plainChat(r.o.body)"), "other-chats strip goes through plainChat");
  void strip;

  // wiring: every place that prints chat messages passes the message type and goes through plainChat
  assert.match(read("inbox.js"), /app\.plainChat\(x\.content, x\.type\)/);
  assert.match(read("popup-full.js"), /app\.plainChat\(x\.content, x\.type\)/);
  assert.match(read("popup.js"), /N\.module === 'chat' \? app\.plainChat\(N\.body\)/);
  assert.match(read("inbox.js"), /t\.mod === 'chat' \? app\.plainChat\(h\.body\)/);

  console.log("notifier chat snippet: ok");
})().catch(e => { console.error(e); process.exit(1); });
