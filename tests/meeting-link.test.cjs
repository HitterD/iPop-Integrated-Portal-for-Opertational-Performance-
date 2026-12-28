// js/meeting-link.js: the passcode leaves the #fragment for sessionStorage before anything else reads the address,
// the fragment is stripped (query kept), and nothing outside /calls/j/{9 digits} is touched.
const test = require("node:test");
const assert = require("node:assert");
const path = require("node:path");

function load(href) {
  const url = new URL(href);
  const store = new Map();
  const replaced = [];
  globalThis.sessionStorage = {
    getItem: k => (store.has(k) ? store.get(k) : null), setItem: (k, v) => store.set(k, String(v)), removeItem: k => store.delete(k),
    key: i => [...store.keys()][i] ?? null, get length() { return store.size; },
  };
  globalThis.location = { pathname: url.pathname, search: url.search, hash: url.hash };
  globalThis.history = { state: { s: 1 }, replaceState: (s, t, u) => replaced.push(u) };
  const file = path.join(__dirname, "../src/IPop.Web/wwwroot/js/meeting-link.js");
  delete require.cache[require.resolve(file)];
  const api = require(file);
  return { api, store, replaced };
}

test("a meeting link moves the passcode to sessionStorage and strips the fragment", () => {
  const { api, store, replaced } = load("https://ipop.example/calls/j/482193706#p=483920");
  assert.strictEqual(store.get("ipop.meet.pc.482193706"), "483920");
  assert.deepStrictEqual(replaced, ["/calls/j/482193706"]);
  assert.strictEqual(api.take("482193706"), "483920");
  api.forget("482193706");
  assert.strictEqual(api.take("482193706"), null);
});

test("the query is kept, a broken fragment is still removed and nothing is stored", () => {
  const { store, replaced } = load("https://ipop.example/calls/j/482193706?x=1#p=48392");
  assert.strictEqual(store.size, 0);
  assert.deepStrictEqual(replaced, ["/calls/j/482193706?x=1"]);
});

test("other pages and fragments are left alone", () => {
  for (const href of ["https://ipop.example/calls?tab=rooms#p=483920", "https://ipop.example/calls/j/082193706#p=483920",
    "https://ipop.example/callsx/j/482193706#p=483920", "https://ipop.example/notes#p=483920"]) {
    const { store, replaced } = load(href);
    assert.strictEqual(store.size, 0, href);
    assert.deepStrictEqual(replaced, [], href);
  }
});

test("keep only stores a 6-digit passcode for a valid Meeting ID; clearAll removes every meeting passcode only", () => {
  const { api, store } = load("https://ipop.example/dashboard");
  api.keep("482193706", "111222");
  api.keep("482193706x", "111222");
  api.keep("123456789", "12345");
  store.set("ipop.refresh", "keep-me");
  assert.strictEqual(api.take("482193706"), "111222");
  assert.strictEqual(api.take("123456789"), null);
  api.clearAll();
  assert.strictEqual(api.take("482193706"), null);
  assert.strictEqual(store.get("ipop.refresh"), "keep-me");
});

test("the path is matched like the router: any letter case", () => {
  const { store, replaced } = load("https://ipop.example/Calls/J/482193706#p=483920");
  assert.strictEqual(store.get("ipop.meet.pc.482193706"), "483920");
  assert.deepStrictEqual(replaced, ["/Calls/J/482193706"]);
});
