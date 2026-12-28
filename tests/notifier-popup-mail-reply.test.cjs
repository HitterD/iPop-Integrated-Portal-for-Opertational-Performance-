// Run with: node tests/notifier-popup-mail-reply.test.cjs
// Notifier popup Reply / Reply all from a mail (src/IPop.Notifier/Ui/popup-loaders.js): actually runs view.send against
// a fake iPop API, so a broken loader (the 1.9.0 split once shadowed `plan` → ReferenceError) fails here.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const ui = path.join(__dirname, "../src/IPop.Notifier/Ui");
const esc = s => String(s ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
const win = { app: { esc } };
const sandbox = { window: win, IC: n => n, crypto: { randomUUID: () => "u" }, timeShort: s => s, app: { plainChat: s => s, stripTags: s => s }, document: {}, Date, Math, Number, Promise };
vm.runInNewContext(fs.readFileSync(path.join(ui, "who.js"), "utf8"), sandbox);
vm.runInNewContext(fs.readFileSync(path.join(ui, "popup-chat.js"), "utf8"), sandbox); // popup.html loads it before the loaders
vm.runInNewContext(fs.readFileSync(path.join(ui, "popup-loaders.js"), "utf8"), sandbox);
const L = win.popupLoaders;

const MID = "11111111-2222-4333-8444-555555555555";
const mail = {
  id: MID, subject: "Stok opname Kalosi", senderName: "Hendra Gunawan", senderNik: "0002", senderIsActive: true, canReplyAll: true,
  body: "<p>Tolong kirim <b>laporan</b></p>", sentAt: "2026-12-16T02:00:00Z", recipients: [
    { nik: "0001", name: "Me", recipientType: "to" }, { nik: "0003", name: "Rina", recipientType: "to" }, { nik: "0004", name: "Agus", recipientType: "cc" }],
  attachments: [],
};

async function setup(sendAnswer, who = {}) {
  const calls = [];
  const api = async (method, p, body) => {
    calls.push({ method, path: p, body });
    if (method === "GET" && p === `api/mail/${MID}`) return { ok: true, status: 200, json: mail };
    if (p === "api/mail/send") return sendAnswer;
    return { ok: true, status: 200, json: {} };
  };
  const view = { tools: [], chips: [], fa: {} };
  const noop = () => { };
  const loaders = L.make({ N: { id: "n1", module: "mail", targetUrl: `/mail?mailId=${MID}`, title: "x", body: "" }, view, NIK: "0001", ME: "Me", UID: who.userId, api,
    image: noop, esc, post: noop, snack: noop, id: re => `/mail?mailId=${MID}`.match(re)?.[1], G: "([0-9a-fA-F-]{36})",
    openIPop: noop, markRead: () => api("POST", "api/notifications/v1/notifications/n1/read"), openTool: l => ({ label: l, run: noop }),
    readTool: { label: "Mark as read", run: noop }, snoozeTool: () => ({ label: "Snooze", run: noop }), closeOut: noop, finish: noop,
    okSnack: noop, failSnack: noop, departmentOf: async () => null, saveRead: noop });
  await loaders.mail();
  return { view, calls };
}

(async () => {
  // Reply: to the sender only, the quote escapes the sender name, the mail and the notification are marked read.
  let { view, calls } = await setup({ ok: true, status: 200, json: { success: true } });
  assert.equal(typeof view.send, "function");
  assert.ok(view.tools.some(t => /Reply all/.test(t.label)), "Reply all offered when it reaches more people");
  view.replyAll = false;
  assert.equal(await view.send("<p>Siap Pak</p>", []), null);
  let sent = calls.find(c => c.path === "api/mail/send").body;
  assert.deepEqual([...sent.to], ["0002"]);
  assert.deepEqual([...sent.cc], []);
  assert.equal(sent.subject, "Re: Stok opname Kalosi");
  assert.match(sent.body, /^<p>Siap Pak<\/p><details class="mail-quote">/);
  assert.match(sent.body, /Hendra Gunawan wrote:/);
  assert.equal(sent.inReplyToId, MID);
  assert.ok(calls.some(c => c.path === `api/mail/${MID}/read`));
  assert.ok(calls.some(c => c.path === "api/notifications/v1/notifications/n1/read"));

  // Reply all: sender + the other To in To, Cc kept, never me; attachments go along.
  ({ view, calls } = await setup({ ok: true, status: 200, json: { success: true } }));
  view.replyAll = true;
  assert.equal(await view.send("<p>Semua</p>", ["att-1"]), null);
  sent = calls.find(c => c.path === "api/mail/send").body;
  assert.deepEqual([...sent.to], ["0002", "0003"]);
  assert.deepEqual([...sent.cc], ["0004"]);
  assert.deepEqual([...sent.attachmentIds], ["att-1"]);

  // The server stops sending other people's NIK to a normal user (Mail:HideNik): the reply goes by user id, my own NIK still marks me.
  Object.assign(mail, { senderId: "id-2", senderNik: "", recipients: [
    { userId: "id-1", nik: "0001", name: "Me", recipientType: "to" }, { userId: "id-3", nik: "", name: "Rina", recipientType: "to" },
    { userId: "id-4", nik: "", name: "Agus", recipientType: "cc" }, { userId: "id-1", nik: "0001", name: "Me", recipientType: "cc" }] });
  ({ view, calls } = await setup({ ok: true, status: 200, json: { success: true } }));
  view.replyAll = true;
  assert.equal(await view.send("<p>Semua</p>", []), null);
  sent = calls.find(c => c.path === "api/mail/send").body;
  assert.deepEqual([...sent.to], ["id-2", "id-3"]);
  assert.deepEqual([...sent.cc], ["id-4"]);

  // Mail:HideNik and later every NIK blank, mine too: my own rows are told apart by user id and never get my reply.
  Object.assign(mail, { senderId: "id-2", senderNik: "", recipients: [
    { userId: "id-1", nik: "", name: "Me", recipientType: "to" }, { userId: "id-3", nik: "", name: "Rina", recipientType: "to" },
    { userId: "id-4", nik: "", name: "Agus", recipientType: "cc" }, { userId: "id-1", nik: "", name: "Me", recipientType: "cc" }] });
  ({ view, calls } = await setup({ ok: true, status: 200, json: { success: true } }, { userId: "id-1" }));
  view.replyAll = true;
  assert.equal(await view.send("<p>Semua</p>", []), null);
  sent = calls.find(c => c.path === "api/mail/send").body;
  assert.deepEqual([...sent.to], ["id-2", "id-3"]);
  assert.deepEqual([...sent.cc], ["id-4"]);
  // My own mail, replying: goes to the others, never to me (by id even when no NIK is left).
  Object.assign(mail, { senderId: "id-1" });
  ({ view, calls } = await setup({ ok: true, status: 200, json: { success: true } }, { userId: "id-1" }));
  view.replyAll = false;
  assert.equal(await view.send("<p>Ping</p>", []), null);
  sent = calls.find(c => c.path === "api/mail/send").body;
  assert.deepEqual([...sent.to], ["id-3"]);

  // A refused send returns the server's reason (shown under the reply box), nothing is marked read.
  ({ view, calls } = await setup({ ok: false, status: 400, json: { message: "Recipient not found" } }));
  assert.equal(await view.send("<p>x</p>", []), "Recipient not found");
  assert.ok(!calls.some(c => c.path === `api/mail/${MID}/read`));

  // popup.js: a throwing send never leaves the button stuck at "Sending…".
  const popupJs = fs.readFileSync(path.join(ui, "popup.js"), "utf8");
  assert.match(popupJs, /try \{ fail = await \(view\.reply\.rich \? view\.send\(clean\(ed\), ids\) : view\.send\(text\)\); \}\s*catch/);
  assert.match(popupJs, /try \{ fail = await \(view\.reply\?\.rich \? view\.send\(html, ids\) : view\.send\(text\)\); \}\s*catch/);
  console.log("notifier popup mail reply: ok");
})().catch(e => { console.error(e); process.exit(1); });
