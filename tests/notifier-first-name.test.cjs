// Run with: node tests/notifier-first-name.test.cjs
// BIGIS 467: the Notifier never calls someone by an initial. window.firstName (Ui/bridge.js, loaded by every page) is the
// page-side twin of PersonName.First, so it runs the very cases PersonNameTests pins for the C# rule.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const root = path.join(__dirname, "..");
const ui = path.join(root, "src/IPop.Notifier/Ui");
const read = f => fs.readFileSync(f, "utf8").replace(/\r/g, "");

const win = { addEventListener() {} };
win.window = win;
vm.runInNewContext(read(path.join(ui, "bridge.js")), {
  window: win, document: { addEventListener() {}, documentElement: {} }, MutationObserver: class { observe() {} }, IC: () => "",
});

const tests = read(path.join(root, "tests/IPop.Tests/PersonNameTests.cs"));
const theory = tests.slice(0, tests.indexOf("public void First_is_the_first_word"));
const block = theory.slice(theory.lastIndexOf("[Theory]"));
const cases = [...block.matchAll(/\[InlineData\((null|"(?:[^"\\]|\\.)*"), ("(?:[^"\\]|\\.)*")\)\]/g)]
  .map(m => [JSON.parse(m[1]), JSON.parse(m[2])]);
assert.ok(cases.length >= 12, "the C# cases were found");
for (const [raw, expected] of cases) assert.equal(win.firstName(raw), expected, `firstName(${JSON.stringify(raw)})`);
assert.equal(win.firstName(undefined), "");

// No page cuts a name to its first word on its own any more.
for (const f of fs.readdirSync(ui).filter(f => f.endsWith(".js") && !/\.(min|umd)\./.test(f) && f !== "inbox-model.js")) {
  assert.doesNotMatch(read(path.join(ui, f)), /split\((' '|\/\\s\+\/)\)\[0\]/, `${f} takes a raw first word`);
}
// The app's own "Name (ICT)" uses the C# rule itself, compiled into the Notifier.
assert.match(read(path.join(root, "src/IPop.Notifier/Windows/NotifierApp.Remote.cs")), /PersonName\.First\(n\)/);
assert.match(read(path.join(root, "src/IPop.Notifier/IPop.Notifier.csproj")), /IPop\.Application\\PersonName\.cs/);

// popup-full's bare "ICT" (the team, not a person) stays as written, not "Ict".
assert.match(read(path.join(ui, "popup-full.js")), /const first = n => n === 'ICT' \? n : window\.firstName\(n\);/);

console.log("notifier-first-name: ok");
