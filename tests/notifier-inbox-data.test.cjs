// Run with: node tests/notifier-inbox-data.test.cjs
// Notifier stage 3 Inbox (contract notif §3, 4, 7, 15): Needs action and Done cover every row, tags filter on the server,
// Done acts on whole groups, an older server behaves as before, and a failed load never looks like an empty Inbox.
const assert = require("node:assert/strict");
const path = require("node:path");

const ui = path.join(__dirname, "../src/IPop.Notifier/Ui");
const D = require(path.join(ui, "inbox-data.js"));
const M = require(path.join(ui, "inbox-model.js"));
const MAIL = "55555555-5555-5555-5555-555555555555";

const row = (id, minute, o) => Object.assign({ id, type: "system", title: "t", body: "", at: `2026-12-28T08:${String(minute).padStart(2, "0")}:00.000001Z`, isRead: false, priority: "normal" }, o);

/// A fake server: answers by path; `down` = paths that fail; `calls` = what was asked.
function server(o = {}) {
  const s = Object.assign({ old: false, live: [], needs: [], done: [], tagged: [], tagFilter: [], importantOnly: false, down: [], calls: [] }, o);
  const ok = json => ({ ok: true, status: 200, json });
  s.api = async (method, url, body) => {
    s.calls.push({ method, url, body });
    if (s.down.some(d => url.includes(d))) return { ok: false, status: 500, json: null };
    if (url.endsWith("preferences/focus")) {
      if (s.old) return { ok: false, status: 404, json: null };
      if (method === "PUT") s.tagFilter = body.tagFilter;
      return ok({ importantOnly: s.importantOnly, hideContent: false, tagFilter: s.tagFilter });
    }
    if (url.endsWith("groups/actions")) return ok({ updated: 1 });
    const list = /status=needs/.test(url) ? s.needs : /status=done/.test(url) ? s.done : /tag=/.test(url) ? s.tagged : s.live;
    return ok({ items: list.map(x => ({ ...x })), totalCount: list.length });
  };
  return s;
}
const asked = (s, re) => s.calls.filter(c => re.test(c.url));

(async () => {
  // ── an older server: one list, no filters, nothing new ──
  let s = server({ old: true, live: [row("a", 1)] });
  let d = D.create(s.api);
  assert.equal(await d.load("live"), true);
  assert.equal(d.supported(), false);
  assert.equal(asked(s, /status=|tag=/).length, 0, "an older server would ignore status=needs and answer everything");
  assert.equal(d.rows().length, 1);
  assert.equal("openNeeds" in d.rows()[0], false);
  assert.equal(await d.load("done"), true);
  assert.equal(asked(s, /status=done/).length, 0, "there is no Done view there");

  // ── Needs action: every open row, however old, and it stays when read ──
  const old = row("old-sign", 0, { isRead: true, needs: "sign", targetKey: "mail:" + MAIL });
  s = server({ live: [row("new", 30)], needs: [old] });
  d = D.create(s.api);
  await d.load("live");
  assert.deepEqual(d.rows().map(x => x.id), ["new", "old-sign"], "merged, newest first");
  assert.deepEqual(d.rows().map(x => x.openNeeds), [false, true]);
  let threads = M.group(d.rows(), {});
  assert.equal(M.needsAction(threads[1]), true, "read, but still owed");
  assert.equal(M.groupOf(threads[1]), "act");
  assert.equal(M.inView(threads[1], "msg"), false, "not in Messages as well");
  assert.deepEqual([M.counts(threads).act, M.counts(threads).all], [1, 1]);
  s.needs = []; // signed (or marked Done) somewhere else
  s.live = [row("new", 30), row("old-sign", 0, { isRead: true, needs: "sign", needsResolvedAt: "2026-12-28T09:00:00Z" })];
  await d.load("live");
  assert.equal(M.group(d.rows(), {}).filter(M.needsAction).length, 0);

  // ── tags: the account's filter, run on the server ──
  s = server({ live: [row("a", 2), row("u", 1, { tags: ["urgent"], level: "urgent" })], tagged: [row("u", 1, { tags: ["urgent"], level: "urgent" })], tagFilter: ["urgent", "bogus"], importantOnly: true });
  d = D.create(s.api);
  await d.load("live");
  assert.deepEqual(d.tags(), ["urgent"]);
  assert.equal(d.importantOnly(), true);
  assert.equal(asked(s, /tag=urgent$/).length, 1);
  assert.deepEqual(d.shown("live").map(x => x.id), ["u"], "the list is filtered");
  assert.equal(d.rows().length, 2, "the counters are not");
  await d.setTags(["urgent", "sign"]);
  assert.deepEqual(s.calls.at(-1).body, { tagFilter: ["urgent", "sign"] }, "only tagFilter is sent: the other settings stay");
  await d.load("live");
  assert.equal(asked(s, /tag=urgent,sign$/).length, 1);
  s.down = ["preferences/focus"];
  assert.equal(await d.setTags([]), false);
  assert.deepEqual(d.tags(), ["urgent", "sign"], "not saved: the chips go back");

  // ── Done and Undo on the whole group ──
  const rows = [row("r2", 20, { targetKey: "ticket:1" }), row("r1", 10, { targetKey: "ticket:1" }), row("solo", 5)];
  s = server({ live: rows, needs: [{ ...rows[1], needs: "reply" }] });
  d = D.create(s.api);
  await d.load("live");
  threads = M.group(d.rows(), {});
  assert.equal(threads.length, 2, "one row per targetKey");
  assert.equal(await d.act("done", threads[0].items, threads[0].at), true);
  assert.deepEqual(s.calls.at(-1), { method: "POST", url: "api/notifications/v1/groups/actions", body: { action: "done", keys: ["ticket:1"], upTo: rows[0].at } });
  assert.deepEqual(D.keysOf(threads[1].items), ["r:solo"], "a row on its own is named by its id");
  const restore = d.remove(threads[0].ids);
  assert.deepEqual(d.rows().map(x => x.id), ["solo"]);
  restore();
  assert.deepEqual(d.rows().map(x => x.id), ["r2", "r1", "solo"]);
  restore(); // twice (Undo after a reload) never doubles a row
  assert.equal(d.rows().length, 3);

  // ── the Done view ──
  s = server({ live: [], done: [row("x", 1, { doneAt: "2026-12-28T09:00:00Z", needs: "sign", priority: "high" })] });
  d = D.create(s.api);
  await d.load("done");
  assert.equal(asked(s, /status=done$/).length, 1);
  threads = M.group(d.shown("done"), {});
  assert.equal(threads.length, 1);
  assert.equal(M.needsAction(threads[0]), false, "nothing in Done waits for anything, unread and high as it is");
  assert.equal(M.inView(threads[0], "done"), true);

  // ── a failed load is a failure, never an empty Inbox ──
  s = server({ down: ["/inbox?"] });
  d = D.create(s.api);
  assert.equal(await d.load("live"), false);
  assert.deepEqual([d.loaded("live"), d.failed("live")], [false, true]);
  s = server({ live: [], needs: [row("n", 1)], down: ["status=needs"] });
  d = D.create(s.api);
  assert.equal(await d.load("live"), false);
  assert.equal(d.failed("live"), true, "Needs action unread = not caught up");
  s.down = [];
  assert.equal(await d.load("live"), true);
  assert.equal(d.failed("live"), false);
  s.down = ["/inbox?"];
  await d.load("live");
  assert.equal(d.rows().length, 1, "what was shown stays");
  assert.equal(d.failed("live"), true);
  s.down = ["status=done"];
  await d.load("done");
  assert.deepEqual([d.loaded("done"), d.failed("done")], [false, true]);

  // ── an answer asked for before Done must not bring the row back ──
  let release; const held = new Promise(r => release = r);
  s = server({ live: [row("a", 2, { targetKey: "mail:a" }), row("b", 1)] });
  const plainApi = s.api; let hold = false;
  d = D.create(async (m, u, b) => { const answer = await plainApi(m, u, b); if (hold && /inbox\?/.test(u)) await held; return answer; });
  await d.load("live");
  hold = true;
  const slow = d.load("live");             // asked before Done, answered after it
  await new Promise(r => setImmediate(r));
  const items = d.rows().filter(x => x.id === "a");
  d.remove(["a"]);
  const acted = d.act("done", items, items[0].at);
  await acted; release(); hold = false; await slow;
  assert.deepEqual(d.rows().map(x => x.id), ["b"], "the old answer does not bring the done row back");
  s.live = [row("a", 2, { targetKey: "mail:a" }), row("b", 1)]; // news on it later: a fresh answer shows it
  await d.load("live");
  assert.deepEqual(d.rows().map(x => x.id), ["a", "b"]);

  // ── why something needs action, in the web's words; a chat without a mention is a Message ──
  const owe = (o) => Object.assign({ openNeeds: true }, o);
  const chatRow = (id, o) => row(id, 1, { eventType: "chat.message", type: "chat", targetUrl: "/chat/1", targetKey: "chat:1", ...o });
  const BOSS = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", leaderCtx = { tiers: {}, leaders: [{ id: BOSS, reason: "Manager" }], vips: [] };
  let [t] = M.group([chatRow("h"), owe(chatRow("mn", { eventType: "chat.mention", needs: "reply" }))], leaderCtx);
  assert.deepEqual(t.reason, ["Mentioned you", "at-sign"]);
  assert.equal(M.needsAction(t), true);
  [t] = M.group([chatRow("lead", { actorId: BOSS })], leaderCtx);
  assert.equal(M.needsAction(t), false, "a leader's chat with nothing owed is a Message");
  assert.equal(M.groupOf(t), "msg");
  assert.equal(M.inView(t, "msg"), true);
  assert.equal(t.leader, "Manager", "the leader chip stays");
  [t] = M.group([row("old", 1, { eventType: "chat.message", type: "chat", targetUrl: "/chat/1", actorId: BOSS })], leaderCtx);
  assert.equal(M.needsAction(t), true, "an older server: as before");
  [t] = M.group([chatRow("em", { eventType: "chat.emergency" })], leaderCtx);
  assert.equal(M.needsAction(t), true);
  const reasonOf = needs => M.group([owe(row("x", 1, { needs, targetKey: "k:" + needs, eventType: "mail.new" }))], {})[0].reason[0];
  assert.deepEqual(["urgent", "sign", "rsvp", "ack", "task", "call", "reply", "later"].map(reasonOf),
    ["Needs action", "Signature needed", "Response needed", "Confirm reading", "Task due", "Missed call", "Reply needed", "Needs action"]);

  // ── rows: tags instead of "[URGENT]", the sender once ──
  const mail = M.lineOf(row("m", 1, { type: "mail", eventType: "mail.new", title: "Rina Leader", actorName: "RINA LEADER", body: "[URGENT] [SIGN] Boiler alarm — please check", tags: ["urgent", "sign"] }));
  assert.deepEqual(mail, { who: null, text: "Boiler alarm — please check", tag: null });
  const typed = M.lineOf(row("m2", 1, { type: "mail", eventType: "mail.new", title: "New email from Rina", actorName: "Rina", body: "[URGENT] typed by hand" }));
  assert.deepEqual(typed, { who: "Rina", text: "[URGENT] typed by hand", tag: null }, "no tag on the row = as before");

  // ── wiring ──
  const fs = require("node:fs");
  const read = f => fs.readFileSync(path.join(ui, f), "utf8");
  const html = read("inbox.html"), page = read("inbox.js");
  assert.ok(html.indexOf("inbox-data.js") > 0 && html.indexOf("inbox-data.js") < html.indexOf('inbox.js"'));
  assert.ok(html.indexOf("inbox-mail.js") > 0 && html.indexOf("inbox-mail.js") < html.indexOf('inbox.js"'));
  assert.equal(html.split("data-tags").length - 1, 3, "tag chips: flyout, list pane, table");
  assert.ok(html.indexOf("inbox-tags.js") > 0 && html.indexOf("inbox-tags.js") < html.indexOf('inbox.js"'));
  const bridgeWin = { addEventListener() {} }; bridgeWin.window = bridgeWin;
  require("node:vm").runInNewContext(read("bridge.js"), { window: bridgeWin, document: { addEventListener() {}, documentElement: {} }, MutationObserver: class { observe() {} }, IC: () => "" });
  const A = bridgeWin.app;
  assert.equal(A.mailSubject("[URGENT] Boiler 2 alarm — went off at 10:24", ["urgent"]), "Boiler 2 alarm");
  assert.equal(A.mailPreview("[URGENT] Boiler 2 alarm — went off at 10:24", ["urgent"]), "went off at 10:24");
  assert.equal(A.mailSubject("Only a subject", null), "Only a subject");
  assert.equal(A.stripTags("[URGENT] typed by hand", []), "[URGENT] typed by hand");
  assert.match(A.tagChips(["urgent"]), /class="ntag urgent"[^>]*>URGENT</);
  assert.match(page, /\}\]\], 5000\);/, "Undo of Done is offered for 5 s");
  assert.match(page, /esc\(t\.mod === 'mail' && app\.mailSubject\(h\.body, h\.tags\) \|\| h\.title\)/, "a mail is read under its subject, not its sender");
  assert.match(page, /owed \+ \(owed === 1 \? ' needs' : ' need'\) \+ ' action'/, "read but not done is never \"All caught up\"");
  assert.ok(page.split("\n").length <= 800, "inbox.js stays under 800 lines");

  // The app only forwards allow-listed routes (Core/ApiBridge.cs): every call the data layer makes must be on it.
  const bridge = fs.readFileSync(path.join(ui, "../Core/ApiBridge.cs"), "utf8");
  const allowed = [...bridge.matchAll(/\("(GET|POST|PUT|DELETE)", R\(\$?"((?:[^"\\]|\\.)*)"\)\)/g)]
    .map(m => [m[1], new RegExp(m[2].replace(/\\\\/g, "\\").replaceAll("{G}", "[0-9a-fA-F-]{36}"))]);
  assert.ok(allowed.length > 40, "allow list read");
  const may = (method, url) => allowed.some(([m, re]) => m === method && re.test(url));
  s = server({ live: [row("a", 1)], tagged: [], tagFilter: ["urgent", "sign"] });
  d = D.create(s.api);
  await d.load("done"); await d.load("live"); await d.load("done", true);
  await d.act("done", [row("a", 1)], "2026-12-28T08:00:00Z"); await d.setTags(["kpi"]);
  for (const c of s.calls) assert.ok(may(c.method, c.url), `the bridge allows ${c.method} ${c.url}`);
  assert.ok(!may("DELETE", "api/notifications/v1/preferences/focus"));

  console.log("notifier inbox data: ok");
})().catch(e => { console.error(e); process.exit(1); });
