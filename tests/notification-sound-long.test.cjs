// Run with: node tests/notification-sound-long.test.cjs
// An URGENT mail is heard twice; any other notification once.
const assert = require("node:assert/strict");
const path = require("node:path");

const starts = [];
class FakeCtx {
  constructor() { this.state = "running"; this.destination = {}; this.currentTime = 10; }
  createGain() { return { gain: { value: 1 }, connect() { }, disconnect() { } }; }
  createBufferSource() { return { connect() { }, disconnect() { }, start(at) { starts.push(at); }, stop() { } }; }
  decodeAudioData() { return Promise.resolve({ duration: 1 }); }
  resume() { return Promise.resolve(); }
}
globalThis.fetch = () => Promise.resolve({ ok: true, arrayBuffer: () => Promise.resolve(new ArrayBuffer(1)) });
globalThis.window = globalThis;
globalThis.AudioContext = FakeCtx;
globalThis.localStorage = { getItem: () => null, setItem() { } };
globalThis.addEventListener = () => { };
globalThis.removeEventListener = () => { };
globalThis.document = { visibilityState: "visible" };
require(path.join(__dirname, "../src/IPop.Web/wwwroot/js/sounds.js"));
const flush = () => new Promise(r => setTimeout(r, 0));

(async () => {
  globalThis.ipopSound.playFor("mail", false);
  await flush();
  assert.deepEqual(starts, [undefined], "one sound");

  starts.length = 0;
  globalThis.ipopSound.playFor("mail", false, true);
  await flush();
  assert.deepEqual(starts, [undefined, 11.15], "twice, the second right after the first");
  console.log("notification sound long: ok");
})();
