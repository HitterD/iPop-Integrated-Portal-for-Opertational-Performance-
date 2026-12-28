// js/meeting-invite.js: WhatsApp = the whole text to the clipboard first, then the app (whatsapp://) in a new tab (navigating this
// page would fire beforeunload and LiveKit would leave the meeting), never a web address.
const test = require("node:test");
const assert = require("node:assert");
const path = require("node:path");

function load(copy) {
  const log = [];
  globalThis.ipopLinks = { copy: async t => { log.push(["copy", t]); return copy(); } };
  globalThis.document = {
    body: { appendChild() { } },
    createElement: tag => ({ style: {}, click() { log.push(["open", tag, this.href, this.target]); }, remove() { } }),
  };
  const file = path.join(__dirname, "../src/IPop.Web/wwwroot/js/meeting-invite.js");
  delete require.cache[require.resolve(file)];
  return { api: require(file), log };
}

test("copies first, then opens the app with the same text", async () => {
  const { api, log } = load(() => true);
  assert.equal(await api.whatsApp("hello #p=1", "whatsapp://send?text=hello%20%23p%3D1"), true);
  assert.deepEqual(log, [["copy", "hello #p=1"], ["open", "a", "whatsapp://send?text=hello%20%23p%3D1", "_blank"]]);
});

test("a refused clipboard is reported and the app still opens", async () => {
  const { api, log } = load(() => { throw new Error("no"); });
  assert.equal(await api.whatsApp("t", "whatsapp://send?text=t"), false);
  assert.equal(log[1][0], "open");
});

test("never opens a web address", async () => {
  const { api, log } = load(() => true);
  for (const u of ["https://wa.me/?text=t", "https://web.whatsapp.com/send?text=t", "javascript:alert(1)"]) await api.whatsApp("t", u);
  assert.equal(log.filter(l => l[0] === "open").length, 0);
});
