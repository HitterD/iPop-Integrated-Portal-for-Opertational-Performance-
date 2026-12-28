// Run with: node tests/notifier-settings-focus.test.cjs
// Settings › Popups › Important only and Hide content (Ui/settings-focus.js): the account's settings, only the changed
// field is sent, an older server has neither row, Hide content only where the server offers it, a failed save goes back.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const src = fs.readFileSync(path.join(__dirname, "../src/IPop.Notifier/Ui/settings-focus.js"), "utf8");
const el = () => {
  const e = { hidden: true, on: {}, attrs: {}, classes: new Set(), setAttribute(k, v) { e.attrs[k] = v; }, addEventListener(t, h) { e.on[t] = h; } };
  e.classList = { toggle: (c, v) => (v ? e.classes.add(c) : e.classes.delete(c)) };
  return e;
};
const wait = () => new Promise(r => setImmediate(r));
const plain = v => JSON.parse(JSON.stringify(v));

/** Runs the script against a fake server; `answer(method, body)` → the API result. */
function page(answer) {
  const els = Object.fromEntries(["importantRow", "important", "importantFail", "hideContentRow", "hideContent", "hideContentFail"].map(id => [id, el()]));
  const listeners = {}, calls = [];
  const api = async (method, p, body) => { calls.push({ method, path: p, body }); return answer(method, body); };
  vm.runInNewContext(src, { window: { app: { api, on: (t, h) => (listeners[t] = h) } }, document: { getElementById: id => els[id] } });
  return { ...els, calls, open: async () => { await listeners.settings(); }, changed: async () => { await listeners.focus(); } };
}
/** A server with these focus settings; a PUT changes only what it is sent. */
const server = state => (method, body) => {
  if (method === "PUT") Object.assign(state, plain(body));
  return { ok: true, status: 200, json: { ...state } };
};
const PATH = "api/notifications/v1/preferences/focus";

(async () => {
  // An older server: neither row.
  let p = page(() => ({ ok: false, status: 404, json: null }));
  await p.open();
  assert.equal(p.importantRow.hidden, true);
  assert.equal(p.hideContentRow.hidden, true);

  // Today's server does not offer Hide content: only Important only shows.
  const state = { importantOnly: true, hideContent: false, hideContentAvailable: false, tagFilter: ["kpi"] };
  p = page(server(state));
  await p.open();
  assert.equal(p.importantRow.hidden, false);
  assert.equal(p.hideContentRow.hidden, true);
  assert.equal(p.important.attrs["aria-checked"], "true");

  // A click sends only the field changed; the keyboard switches it too.
  p.important.on.click(); await wait();
  assert.deepEqual(plain(p.calls.at(-1)), { method: "PUT", path: PATH, body: { importantOnly: false } });
  assert.equal(p.important.attrs["aria-checked"], "false");
  assert.ok(!p.important.classes.has("on"));
  p.important.on.keydown({ key: " ", preventDefault() {} }); await wait();
  assert.equal(p.important.attrs["aria-checked"], "true");

  // The server starts offering Hide content (read again on focusChanged), and it saves on its own.
  state.hideContentAvailable = true;
  await p.changed();
  assert.equal(p.hideContentRow.hidden, false);
  assert.equal(p.hideContent.attrs["aria-checked"], "false");
  p.hideContent.on.click(); await wait();
  assert.deepEqual(plain(p.calls.at(-1)), { method: "PUT", path: PATH, body: { hideContent: true } });
  assert.equal(p.hideContent.attrs["aria-checked"], "true");
  assert.equal(p.important.attrs["aria-checked"], "true", "the other switch is left as it was");

  // Changed on the web: read again.
  Object.assign(state, { importantOnly: false, hideContent: false });
  await p.changed();
  assert.equal(p.important.attrs["aria-checked"], "false");
  assert.equal(p.hideContent.attrs["aria-checked"], "false");

  // The save fails: back to what the account has, and only that row says so.
  p = page((method, body) => method === "PUT" ? { ok: false, status: 503, json: null } : server({ importantOnly: false, hideContent: false, hideContentAvailable: true })(method, body));
  await p.open();
  p.hideContent.on.click(); await wait();
  assert.equal(p.hideContent.attrs["aria-checked"], "false");
  assert.equal(p.hideContentFail.hidden, false);
  assert.equal(p.importantFail.hidden, true);

  const html = fs.readFileSync(path.join(__dirname, "../src/IPop.Notifier/Ui/settings.html"), "utf8");
  const at = id => html.indexOf(`id="${id}"`);
  assert.ok(at("popups") < at("importantRow") && at("importantRow") < at("hideContentRow") && at("hideContentRow") < at("meet"), "below Show popups, in the mockup's order");
  assert.ok(html.indexOf("settings-focus.js") > html.indexOf('src="settings.js"'));
  // The rows' "small{display:block}" would override the hidden attribute: the "couldn't save" line showed after a good save.
  // More specific than that rule and after it, or it still shows.
  assert.ok(html.indexOf(".row .t small[hidden]{display:none}") > html.indexOf(".row .t small{display:block"));
  console.log("notifier-settings-focus: ok");
})().catch(e => { console.error(e); process.exit(1); });
