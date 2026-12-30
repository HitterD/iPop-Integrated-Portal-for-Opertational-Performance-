// Run with: node tests/notifier-meeting-ring.test.cjs
// The meeting ring card (Ui/meeting-ring.js) draws what the app sends and answers once. The page script actually runs.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const ui = f => fs.readFileSync(path.join(__dirname, "../src/IPop.Notifier/Ui", f), "utf8");
const draw = message => {
  const posted = [], on = {}, buttons = ["close", "decline", "join"].map(a => ({ dataset: { a }, disabled: false }));
  const root = { innerHTML: "", querySelectorAll: () => buttons };
  const app = { post: m => posted.push(m.type), ready: () => posted.push("ready"), on: (t, h) => on[t] = h,
    esc: s => String(s).replace(/[&<>"']/g, c => `&#${c.charCodeAt(0)};`) };
  vm.runInNewContext(ui("meeting-ring.js"), { window: { app }, app, document: { getElementById: () => root },
    IC: () => "", ICON: { x: "x" }, initials: () => "Y", avatarColor: () => "#000" });
  on.ring(message);
  return { posted, buttons, html: root.innerHTML };
};

const full = draw({ from: "Yudi <b>", title: "Robusta sync", room: "Robusta", people: 3 });
assert.match(full.html, /Yudi &#60;b&#62;/, "names are escaped");
assert.match(full.html, /Robusta sync · Robusta · 3 people/);
assert.match(full.html, />Decline</);
assert.match(full.html, />Join</);
full.buttons[2].onclick();
assert.deepEqual(full.posted, ["ready", "join"]);
assert.ok(full.buttons.every(b => b.disabled), "one answer only");

// Hide content: the app sends no title or room.
assert.doesNotMatch(draw({ from: "Yudi", title: null, room: null, people: 1 }).html, /Robusta|people/);
console.log("notifier-meeting-ring: ok");
