// Run with: node tests/notifier-popup-hidden.test.cjs
// The server's focus fields on the page side: Hide content pop-ups read no details, and the Inbox hands the fields
// back to the app when a row is opened as its own window.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");

const ui = f => fs.readFileSync(path.join(__dirname, "../src/IPop.Notifier/Ui", f), "utf8");
const popup = ui("popup.js"), inbox = ui("inbox.js");

// The check comes before the loaders (they are what read the mail, the chat, the ticket…); a window the person opened
// themselves (MANUAL) shows everything.
const load = popup.slice(popup.indexOf("async function load()"));
const hidden = load.indexOf("if (N.hideContent && !MANUAL)");
assert.ok(hidden > 0 && hidden < load.indexOf("window.popupLoaders.make"), "hidden pop-ups stop before the loaders");
const branch = load.slice(hidden, load.indexOf("return;", hidden));
assert.doesNotMatch(branch, /api\(|approvalTools/);
assert.match(branch, /N\.kind === 'approval' \? \[\] : \[readTool\]/); // approvals are never marked read from a pop-up

assert.match(inbox, /level: i\.level, tags: i\.tags, hideContent: i\.hideContent/);

console.log("notifier-popup-hidden: ok");
