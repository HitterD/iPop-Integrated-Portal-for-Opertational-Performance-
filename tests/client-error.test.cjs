// Run with: node tests/client-error.test.cjs
// "An unhandled error has occurred": the bar is reported once (path only, no query) and, when a new build is
// deployed, the tab reloads by itself at most once per 5 minutes, so a build that fails on load cannot loop.
const assert = require("node:assert/strict");
const path = require("node:path");
const vm = require("node:vm");
const fs = require("node:fs");

const src = fs.readFileSync(path.join(__dirname, "../src/IPop.Web/wwwroot/js/client-error.js"), "utf8");

function page({ newer, busy = false, session }) {
  const posts = [], observers = [];
  let reloads = 0;
  const msg = { textContent: "Something went wrong" };
  const ui = { style: { display: "none" }, querySelector: () => msg };
  const ctx = {
    console: { error: () => { } },
    location: { pathname: "/mail/inbox", search: "?q=secret", reload: () => { reloads++; } },
    sessionStorage: session,
    fetch: (url, opt) => { posts.push({ url, body: JSON.parse(opt.body) }); return Promise.resolve({}); },
    addEventListener: () => { },
    document: { readyState: "complete", getElementById: () => ui, addEventListener: () => { } },
    getComputedStyle: el => ({ display: el.style.display }),
    MutationObserver: class { constructor(cb) { observers.push(cb); } observe() { } },
    ipopVersion: { newer: async () => newer, busy: () => busy, current: () => "sig" },
    Date,
    JSON,
    String,
  };
  ctx.window = ctx;
  vm.runInNewContext(src, ctx);
  return {
    ctx, posts, msg,
    get reloads() { return reloads; },
    async showError(text) {
      ctx.console.error(text);
      ui.style.display = "block";
      observers.forEach(cb => cb());
      observers.forEach(cb => cb());   // Blazor may toggle it more than once
      await new Promise(r => setTimeout(r, 0));
    },
  };
}

function storage() {
  const m = new Map();
  return { getItem: k => (m.has(k) ? m.get(k) : null), setItem: (k, v) => m.set(k, String(v)) };
}

(async () => {
  // New build deployed: report once, reload once.
  const session = storage();
  const p1 = page({ newer: true, session });
  await p1.showError("Unhandled exception rendering component: boom\n   at IPop.Web.Pages.Mail");
  assert.equal(p1.posts.length, 1, "reported exactly once");
  assert.equal(p1.posts[0].url, "/api/diagnostics/client-error");
  assert.equal(p1.posts[0].body.path, "/mail/inbox", "path only, never the query string");
  assert.match(p1.posts[0].body.message, /boom/);
  assert.match(p1.posts[0].body.stack, /IPop\.Web\.Pages\.Mail/);
  assert.equal(p1.reloads, 1, "a stale tab reloads by itself");

  // Same tab after that reload, still failing: no second automatic reload (no loop).
  const p2 = page({ newer: true, session });
  await p2.showError("boom again");
  assert.equal(p2.reloads, 0, "at most one automatic reload per 5 minutes");
  assert.match(p2.msg.textContent, /new version/i);

  // Same build: report only, keep the bar.
  const p3 = page({ newer: false, session: storage() });
  await p3.showError("boom");
  assert.equal(p3.reloads, 0);
  assert.equal(p3.posts.length, 1);

  // A call or a draft is open: never reload under it.
  const p4 = page({ newer: true, busy: true, session: storage() });
  await p4.showError("boom");
  assert.equal(p4.reloads, 0);

  // A microphone that failed in a call: step + error name, once each, and no meeting code in the path.
  const p5 = page({ newer: false, session: storage() });
  p5.ctx.location.pathname = "/calls/j/123456789";
  p5.ctx.ipopClientError.audio("meeting-mic", "NotAllowedError denied");
  p5.ctx.ipopClientError.audio("meeting-mic", "NotAllowedError denied");
  p5.ctx.ipopClientError.audio("mic", undefined);
  assert.deepEqual(p5.posts.map(x => [x.body.kind, x.body.path, x.body.message]), [["audio", "/calls", "meeting-mic NotAllowedError denied"], ["audio", "/calls", "mic Error"]]);

  console.log("client-error.test.cjs: ok");
})().catch(e => { console.error(e); process.exit(1); });
