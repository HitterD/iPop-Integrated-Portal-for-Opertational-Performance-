// Run with: node tests/notifier-silent-sound.test.cjs
// A KPI mail is shown, not heard: the server marks it sound "none". The Windows Notifier and the Android app must follow
// it. Both are compiled apps, so this checks the wiring in the source; the Notifier rule itself is tested in
// NotifierSilentSoundTests and the Android rule in android/native/checks (gradlew :checks:callChecks).
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");

const root = path.join(__dirname, "..");
const read = p => fs.readFileSync(path.join(root, p), "utf8").replace(/\r\n/g, "\n");
/** The text of one record/method: from `start` up to the next blank line. */
const block = (text, start) => {
  const at = text.indexOf(start);
  assert.ok(at >= 0, `missing: ${start}`);
  return text.slice(at, text.indexOf("\n\n", at));
};

// ── Windows Notifier ──
const models = read("src/IPop.Notifier/Core/Models.cs");
for (const record of ["public sealed record Delivery(", "public sealed record InboxItem("])
  assert.match(block(models, record), /string\? Sound = null/, `${record} reads "sound"`);
for (const from of ["public static Notice From(Delivery d)", "public static Notice From(InboxItem i,"])
  assert.match(block(models, from), /Silent = NotifierSettings\.IsSilent\([di]\.Sound\)/, `${from} keeps it`);

const sounds = read("src/IPop.Notifier/Core/Sounds.cs");
assert.match(block(sounds, "public static string? For(Notice n)"), /if \(n\.Silent\) return null;/, "a silent notice has no sound file");
assert.match(sounds, /public static void Play\(Notice n, NotifierSettings s\) => Play\(For\(n\), s,/, "Play(notice) goes through For, so silent stays silent");

// Every notification sound goes through Sounds.For (chat toasts through ForModule: chat is never sent with a sound).
const windows = path.join(root, "src/IPop.Notifier/Windows");
for (const file of fs.readdirSync(windows).filter(f => f.startsWith("PopupManager"))) {
  const plays = read(`src/IPop.Notifier/Windows/${file}`).match(/Sounds\.Play\([^\n]*/g) ?? [];
  for (const play of plays) assert.ok(play.startsWith("Sounds.Play(n, s)"), `${file}: ${play}`);
}
// The Windows toast itself has no sound of its own, so nothing else can ring.
assert.match(read("src/IPop.Notifier/Windows/Toasts.cs"), /new ToastAudio \{ Silent = true \}/);

// ── Android app ──
const app = "android/native/app/src/main/java/id/co/santos/ipop";
assert.match(read(`${app}/PushSound.kt`), /d\["sound"\] == "none"/, 'FCM data "sound" = "none"');
const notifier = read(`${app}/Notifier.kt`);
assert.match(notifier.slice(notifier.indexOf("private fun general("), notifier.indexOf("// ── kind = chat")),
  /\.setSilent\(PushSound\.silent\(d\)\)/, "the general notification follows it");
assert.match(read("android/native/checks/build.gradle"), /'PushSound\.kt'/, "the JVM checks compile the rule");

console.log("notifier-silent-sound: ok");
