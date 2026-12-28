// Run with: node tests/notifier-ticket-reply.test.cjs
// A ticket reply from the Notifier carries a clientRequestId (src/IPop.Notifier/Ui/bridge.js): Send again with the
// same words keeps it, so iDesk stores the reply once; other words, or a new message after a sent one, get a new one.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const { randomUUID } = require("node:crypto");

const ui = path.join(__dirname, "../src/IPop.Notifier/Ui");
const read = f => fs.readFileSync(path.join(ui, f), "utf8");
const posted = [];
let listener, status = 503;
const win = {
  chrome: { webview: {
    addEventListener: (_, h) => listener = h,
    postMessage: m => { if (m.type === "api") { posted.push(m); queueMicrotask(() => listener({ data: { type: "apiResult", id: m.id, status } })); } },
  } },
  document: { addEventListener() {}, querySelector: () => null, querySelectorAll: () => [], documentElement: { classList: { contains: () => false, toggle() {} }, dataset: {} } },
  MutationObserver: class { observe() {} },
  crypto: { randomUUID },
  addEventListener() {},
};
win.window = win;
vm.runInNewContext(read("bridge.js"), win);

(async () => {
  const send = (ref, text) => win.app.ticketReply(ref, text);
  const ids = () => posted.map(m => m.body.clientRequestId);

  assert.equal((await send("t1", "halo")).ok, false);
  await send("t1", "halo");                 // Send again
  await send("t2", "halo");                 // another ticket
  await send("t1", "halo lagi");            // edited
  assert.deepEqual({ ...posted[0].body }, { content: "halo", clientRequestId: ids()[0] });
  assert.equal(posted[0].path, "api/tickets/t1/reply");
  assert.match(ids()[0], /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/);
  assert.equal(ids()[1], ids()[0]);
  assert.notEqual(ids()[2], ids()[0]);
  assert.notEqual(ids()[3], ids()[0]);

  status = 200;
  assert.equal((await send("t1", "halo lagi")).ok, true);
  assert.equal(ids()[4], ids()[3]);
  await send("t1", "halo lagi");            // the same words again, on purpose
  assert.notEqual(ids()[5], ids()[4]);

  // Both reply windows send through it.
  for (const f of ["inbox.js", "popup-loaders.js"]) {
    assert.match(read(f), /app\.ticketReply\(ref, text\)/, f);
    assert.doesNotMatch(read(f), /api\('POST', `api\/tickets\//, f);
  }
  console.log("notifier ticket reply: ok");
})().catch(e => { console.error(e); process.exit(1); });
