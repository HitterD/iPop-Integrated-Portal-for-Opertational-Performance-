// Run with: node tests/notifier-popup-gone.test.cjs
// A popup of a notification deleted elsewhere: its buttons answer 404, so it says so and closes instead of claiming
// that iPop isn't reachable. A typed quick reply (maximised view) counts as replying. Runs the real popup.js.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const src = fs.readFileSync(path.join(__dirname, "../src/IPop.Notifier/Ui/popup.js"), "utf8");
const win = {};
const noop = () => { };
vm.runInNewContext(src, {
  window: Object.assign(win, { app: { api: noop, image: noop, esc: s => String(s), post: noop, snack: noop, on: noop, ready: noop }, addEventListener: noop }),
  app: { on: noop, ready: noop }, document: { documentElement: { classList: { contains: () => false } } },
  requestAnimationFrame: noop, getComputedStyle: () => ({}), IC: n => n, ICON: {}, MOD: {},
});
const outcome = win.__notifierReadOutcome;
const ok = { ok: true, status: 200 }, gone = { ok: false, status: 404 };

assert.equal(outcome([ok]), "read");
assert.equal(outcome([ok, ok]), "read");
assert.equal(outcome([gone]), "gone");
// Mail: the mail was marked read but its notification is deleted.
assert.equal(outcome([ok, gone]), "gone");
// Only a real network / server failure says "iPop isn't reachable".
assert.equal(outcome([{ ok: false, status: 0 }]), "offline");
assert.equal(outcome([{ ok: false, status: 502 }]), "offline");
assert.equal(outcome([null]), "offline");
assert.equal(outcome([{ ok: false, status: 403 }]), "failed");
assert.equal(outcome([gone, { ok: false, status: 0 }]), "offline", "not sure it is gone: keep the window");

// Snooze uses the same rule, and a made-up chat id without a row is never taken for "deleted".
assert.match(src, /if \(res && isGone\(res\)\) return finishGone\(\);/);
assert.match(src, /: \{ ok: false, status: 0 \};/);
assert.match(src, /This notification no longer exists/);
// A popup brought back after its snooze is not dismissed just because the chat is read.
assert.match(fs.readFileSync(path.join(__dirname, "../src/IPop.Notifier/Ui/popup-chat.js"), "utf8"), /N\.eventType !== .chat\.emergency. && !N\.again\) view\.dismiss = true/);
// The maximised quick reply reports itself.
assert.match(src, /post\(\{ type: 'replying', on: !!inp\.value\.trim\(\) \}\)/);

console.log("notifier-popup-gone: ok");
