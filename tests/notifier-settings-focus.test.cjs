// Run with: node tests/notifier-settings-focus.test.cjs
// Settings › Popups › Important only (Ui/settings-focus.js): the account's setting, only the changed field is sent, an
// older server has no row, and a failed save goes back.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const src = fs.readFileSync(path.join(__dirname, "../src/IPop.Notifier/Ui/settings-focus.js"), "utf8");
const el = () => ({ hidden: true, on: {}, attrs: {}, classes: new Set(),
  classList: null, setAttribute(k, v) { this.attrs[k] = v; }, addEventListener(t, h) { this.on[t] = h; } });
const wait = () => new Promise(r => setImmediate(r));

/** Runs the script against a fake server; `answer(method, body)` → the API result. */
function page(answer) {
  const row = el(), sw = el(), fail = el();
  sw.classList = { toggle: (c, v) => (v ? sw.classes.add(c) : sw.classes.delete(c)) };
  const listeners = {}, calls = [];
  const api = async (method, p, body) => { calls.push({ method, path: p, body }); return answer(method, body); };
  vm.runInNewContext(src, { window: { app: { api, on: (t, h) => (listeners[t] = h) } },
    document: { getElementById: id => ({ importantRow: row, important: sw, importantFail: fail })[id] } });
  return { row, sw, fail, calls, open: async () => { await listeners.settings(); }, changed: async () => { await listeners.focus(); } };
}
const ok = importantOnly => ({ ok: true, status: 200, json: { importantOnly, hideContent: false, tagFilter: ["kpi"] } });

(async () => {
  // An older server: no row.
  let p = page(() => ({ ok: false, status: 404, json: null }));
  await p.open();
  assert.equal(p.row.hidden, true);

  // The account's value; a click sends only importantOnly, the answer is what is shown.
  let server = true;
  p = page((method, body) => { if (method === "PUT") server = body.importantOnly; return ok(server); });
  await p.open();
  assert.equal(p.row.hidden, false);
  assert.equal(p.sw.attrs["aria-checked"], "true");
  p.sw.on.click(); await wait();
  assert.deepEqual(JSON.parse(JSON.stringify(p.calls.at(-1))), { method: "PUT", path: "api/notifications/v1/preferences/focus", body: { importantOnly: false } });
  assert.equal(p.sw.attrs["aria-checked"], "false");
  assert.ok(!p.sw.classes.has("on"));
  p.sw.on.keydown({ key: " ", preventDefault() {} }); await wait();
  assert.equal(p.sw.attrs["aria-checked"], "true", "the keyboard switches it too");

  // Changed on the web: read again.
  server = false;
  await p.changed();
  assert.equal(p.sw.attrs["aria-checked"], "false");

  // The save fails: back to what the account has, and it says so.
  p = page(method => method === "PUT" ? { ok: false, status: 503, json: null } : ok(false));
  await p.open();
  p.sw.on.click(); await wait();
  assert.equal(p.sw.attrs["aria-checked"], "false");
  assert.equal(p.fail.hidden, false);

  const html = fs.readFileSync(path.join(__dirname, "../src/IPop.Notifier/Ui/settings.html"), "utf8");
  assert.ok(html.indexOf('id="popups"') < html.indexOf('id="importantRow"') && html.indexOf('id="importantRow"') < html.indexOf('id="meet"'), "right below Show popups (mockup)");
  assert.ok(html.indexOf("settings-focus.js") > html.indexOf('src="settings.js"'));
  // The rows' "small{display:block}" would override the hidden attribute: the "couldn't save" line showed after a good save.
  // More specific than that rule and after it, or it still shows.
  assert.ok(html.indexOf(".row .t small[hidden]{display:none}") > html.indexOf(".row .t small{display:block"));
  console.log("notifier-settings-focus: ok");
})().catch(e => { console.error(e); process.exit(1); });
