// Run with: node tests/notifier-inbox-ticket.test.cjs
// Notifier v5 (BIGIS 71): the iDesk ticket facts card in the Inbox reading pane (src/IPop.Notifier/Ui/inbox-ticket.js).
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const ui = path.join(__dirname, "../src/IPop.Notifier/Ui");
const win = { app: { esc: s => String(s ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c])) } };
vm.runInNewContext(fs.readFileSync(path.join(ui, "inbox-ticket.js"), "utf8"), { window: win, IC: n => `<i data-lucide="${n}"></i>` });
const T = win.inboxTicket;

// SLA: time left, under an hour = soon (orange), past = overdue.
const now = Date.parse("2026-12-16T08:00:00Z");
assert.deepEqual({ ...T.left("2026-12-16T10:05:00Z", now) }, { late: false, soon: false, text: "2 h 5 min left" });
assert.deepEqual({ ...T.left("2026-12-16T08:40:00Z", now) }, { late: false, soon: true, text: "40 min left" });
assert.deepEqual({ ...T.left("2026-12-16T07:20:00Z", now) }, { late: true, soon: false, text: "40 min overdue" });

// Facts: every field the API gives, escaped; high priority as the act chip; missing ones left out.
const t = { status: "In progress", priority: "High", slaDue: new Date(Date.now() + 30 * 60e3).toISOString(), category: "Printer <Epson>", unit: "Finance",
  createdAt: new Date().toISOString(), description: "Kertas macet", lastComment: { sender: "Agus", content: "OTW", createdAt: new Date().toISOString() } };
const html = T.factsHtml(t);
for (const s of ["Status", "Priority", "SLA due", "Category", "Unit", "Reported", "In progress", "Finance"]) assert.ok(html.includes(s), s);
assert.match(html, /Printer &lt;Epson&gt;/);
assert.match(html, /class="chip act">High/);
assert.match(html, /class="late"/);
assert.doesNotMatch(T.factsHtml({ ...t, unit: null, slaDue: null }), /Unit|SLA due/);
assert.match(T.descHtml(t), /Kertas macet/);
assert.equal(T.descHtml({ ...t, description: null }), "");
assert.match(T.commentHtml(t, x => `<b>${x.name}:${x.text}</b>`), /Latest comment[\s\S]*Agus:OTW/);
assert.equal(T.commentHtml({ ...t, lastComment: null }, () => "x"), "");

// The Inbox loads it, the bridge allows the route, and the shortcut hint line is gone (owner rule).
const inboxHtml = fs.readFileSync(path.join(ui, "inbox.html"), "utf8");
assert.ok(inboxHtml.indexOf("inbox-ticket.js") > 0 && inboxHtml.indexOf("inbox-ticket.js") < inboxHtml.indexOf("inbox.js\""));
assert.doesNotMatch(inboxHtml, /khint|<kbd>/);
const bridge = fs.readFileSync(path.join(__dirname, "../src/IPop.Notifier/Core/ApiBridge.cs"), "utf8");
assert.ok(bridge.includes('("GET", R($"^api/idesk/tickets/{G}$"))'));
assert.ok(bridge.includes('("POST", R($"^api/notifier/approvals/{G}/decision$"))'));
console.log("notifier inbox ticket: ok");
