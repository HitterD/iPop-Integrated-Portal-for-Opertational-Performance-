// How often the room list is read again (C1), in real Chromium with two signed-in browsers of one person. Same servers as
// chat-reconnect.browser.cjs: REST and SignalR are the real ones of tests/IPop.ChatApiHost; sign-in and unrelated modules are stubbed.
// Proves: reading a chat clears its unread count on the other browser without either reading the whole list again; Pinned, Saved,
// Mentions and Search use the list already there; a pop-up asks for its own room only. Mute still re-reads the list everywhere.
// Run: BASE=http://127.0.0.1:5173 CHAT_API=http://127.0.0.1:5295 node tests/chat-room-list-reads.browser.cjs   (CHROME=<path> optional; REPORT=1 only counts)
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const BASE = process.env.BASE || 'http://127.0.0.1:5173', API = process.env.CHAT_API, REPORT = !!process.env.REPORT;
if (!API) { console.error('CHAT_API is not set (start tests/IPop.ChatApiHost and pass its URL)'); process.exit(2); }
const closed = e => /Target page, context or browser has been closed|Target closed|has been closed/i.test(String(e && e.message));
const MESSAGES = 10;

(async () => {
  const users = await (await fetch(API + '/__test/users')).json(), U = nik => users.find(u => u.nik === nik);
  const ME = U('ME-1'), RATNA = U('19-0100'), EKA = U('19-0501');
  const as = (u, path, body, method) => fetch(API + path, { method: method || (body ? 'POST' : 'GET'), headers: { authorization: 'Bearer test.' + u.nik, 'content-type': 'application/json' }, body: body && JSON.stringify(body) })
    .then(async x => { assert.ok(x.ok, `${path} ${x.status}`); return x.json().catch(() => null); });
  const rooms = async tab => (await as(ME, `/api/chat/rooms?tab=${tab}&pageSize=50`)).items;
  const dm = (await rooms('direct')).find(r => r.recipientUserId === RATNA.id), group = (await rooms('groups')).find(r => r.name === 'Line 2 Daily');
  const say = (u, room, content) => as(u, `/api/chat/rooms/${room.id}/messages`, { content, idempotencyKey: crypto.randomUUID(), type: 'text' });
  const row = r => `.room-item:has(.room-name:text-is("${r === dm ? 'Ratna Wulandari' : 'Line 2 Daily'}"))`;

  // An archived chat: the page then loads the archive too, which must not bring the full reads back.
  const { id: old } = await as(ME, '/api/chat/rooms/dm', { recipientId: U('19-0700').id });
  await as(ME, `/api/chat/rooms/${old}/archive`, {});

  const browser = await chromium.launch(process.env.CHROME ? { executablePath: process.env.CHROME } : {});
  const errors = [];
  const open = async () => {
    const ctx = await browser.newContext({ viewport: { width: 1440, height: 900 }, serviceWorkers: 'block' });
    await ctx.addInitScript(() => { try { localStorage.setItem('ipop-theme', 'light'); localStorage.setItem('ipop.refresh', 'r'); } catch {} });
    const page = await ctx.newPage(), lists = [];
    page.on('pageerror', e => errors.push(e.message));
    await page.route(/\/appsettings[^/]*\.json/, r => r.fulfill({ contentType: 'application/json', body: JSON.stringify({ ApiBase: API }) }));
    await page.route(API + '/**', async r => {
      try {
        const req = r.request(), u = new URL(req.url()), p = u.pathname;
        const json = body => r.fulfill({ contentType: 'application/json', headers: { 'access-control-allow-origin': '*' }, body: JSON.stringify(body) });
        if (req.method() === 'OPTIONS') return await r.fallback();
        if (p.startsWith('/hubs/')) return await r.continue();
        if (p === '/api/auth/refresh') return await json({ accessToken: 'test.' + ME.nik, refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: false });
        if (p === '/api/directory/me') return await json({ nik: ME.nik, name: ME.name, department: 'ICT', email: ME.email, status: 'online', roles: ['Employee'], userId: ME.id });
        if (p === '/api/me/permissions') return await json(['chat.read', 'chat.write', 'directory.read']);
        if (/^\/api\/(chat|presence|photos)/.test(p)) {
          if (p === '/api/chat/rooms') lists.push(u.search);
          return await r.fulfill({ response: await r.fetch() });
        }
        if (/^\/api\/(notifications|badges|calls|mail|calendar|directory|news|tickets|hub|search|projects|notes)/.test(p)) return await json(p.includes('badge') || p.endsWith('/unread') ? { count: 0 } : []);
        return await r.fulfill({ status: 404, contentType: 'application/json', headers: { 'access-control-allow-origin': '*' }, body: '{}' });
      } catch (e) { if (!closed(e)) errors.push(`route ${r.request().url()}: ${e.message}`); }
    });
    await page.goto(BASE + '/chat');
    await page.waitForSelector('.compose-btn', { timeout: 90000 });
    await page.click('.tut-x', { timeout: 3000 }).catch(() => {});
    return { page, lists, close: async () => { await page.unrouteAll({ behavior: 'ignoreErrors' }); await ctx.close(); } };
  };
  const settle = p => p.waitForTimeout(900);                             // longer than the 300 ms a reload waits
  const bubble = (p, text) => p.locator('.msg-inner, .bubble').filter({ hasText: text }).first();
  // A full list is both kinds, up to 50 rooms each; `ids=` is only the rooms a pop-up shows.
  const count = {}, check = (name, got, maxOwn) => {
    const full = got.filter(q => !q.includes('ids=')), own = got.length - full.length;
    count[name] = `${full.length} full, ${own} of one room`;
    if (!REPORT) { assert.equal(full.length, 0, `${name}: the full list was read ${full.length} times`); assert.ok(own <= maxOwn, `${name}: ${own} reads of one room, at most ${maxOwn}`); }
  };

  const [a, b] = await Promise.all([open(), open()]);
  await a.page.click(row(dm));
  await say(RATNA, dm, 'warm up'); await bubble(a.page, 'warm up').waitFor({ timeout: 15000 });
  await settle(a.page); await settle(b.page);

  // 1. A reads ten messages as they come; B shows the list only.
  a.lists.length = b.lists.length = 0;
  for (let i = 1; i <= MESSAGES; i++) { await say(RATNA, dm, `reading ${i}`); await bubble(a.page, `reading ${i}`).waitFor({ timeout: 10000 }); await a.page.waitForTimeout(450); }
  await settle(a.page);
  await b.page.waitForSelector(`${row(dm)}:has-text("reading ${MESSAGES}")`, { timeout: 5000 });
  assert.equal(await b.page.locator(`${row(dm)} .room-unread-pill`).count(), 0, 'read on A = no count on B');
  check('reading 10 messages, the tab that reads', a.lists, 0);
  check('reading 10 messages, the other tab', b.lists, MESSAGES);   // a pop-up per message
  assert.equal((await rooms('direct')).find(r => r.id === dm.id).unreadCount, 0);

  // 2. Unread in a chat nobody has open: both count it, and opening it on A clears both.
  const total = (await rooms('groups')).find(r => r.id === group.id).unreadCount + 2;
  await say(EKA, group, 'one'); await say(EKA, group, 'two');
  for (const t of [a, b]) await t.page.waitForSelector(`${row(group)} .room-unread-pill:text-is("${total}")`, { timeout: 5000 }).catch(async () => {
    assert.fail('the group shows ' + await t.page.locator(row(group)).innerText()); });
  await a.page.click(row(group));
  for (const t of [a, b]) await t.page.waitForSelector(`${row(group)} .room-unread-pill`, { state: 'detached', timeout: 5000 });

  // 3. A mute still reaches the other tab.
  await as(ME, `/api/chat/rooms/${group.id}/mute`, { duration: '1h' });
  await settle(b.page); await settle(b.page);
  assert.ok((await rooms('groups')).find(r => r.id === group.id).isMuted);
  b.lists.length = 0;
  await as(ME, `/api/chat/rooms/${group.id}/mute`, null, 'DELETE');
  await b.page.waitForTimeout(1200);
  assert.ok(b.lists.length >= 2, 'a mute change re-reads the list');

  // 4. The pages that only need the names of the rooms.
  a.lists.length = 0;
  for (const p of ['/chat/pins', '/chat/saved', '/chat/mentions', '/chat/search']) {
    await a.page.evaluate(u => window.Blazor.navigateTo(u), p);
    await a.page.waitForURL('**' + p); await settle(a.page);
  }
  check('opening Pinned, Saved, Mentions and Search', a.lists, 0);

  // 5. A pop-up for a chat that is not open (A is on Search now).
  a.lists.length = 0;
  await say(RATNA, dm, 'pop up');
  const shown = await a.page.waitForSelector('.ncp-card', { timeout: 6000 }).then(() => true, () => false);
  assert.ok(shown, 'the pop-up shows');
  await settle(a.page);
  check('one pop-up', a.lists, 1);
  if (!REPORT) assert.ok(a.lists.every(q => q.includes('ids=' + dm.id)), 'only its own room: ' + a.lists.join(' '));

  assert.deepEqual(errors, [], 'no page errors');
  await a.close(); await b.close(); await browser.close();
  for (const [k, v] of Object.entries(count)) console.log(`${k}: ${v}`);
  console.log('ok   room list reads');
})().catch(e => { console.error('FAIL', e.message); process.exit(1); });
process.on('unhandledRejection', e => { if (closed(e)) return; console.error('FAIL (unhandled)', e && e.message); process.exit(1); });
