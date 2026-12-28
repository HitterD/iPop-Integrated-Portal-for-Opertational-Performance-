// The chat after a drop of every hub, as in a deploy (item 765), in real Chromium. Same servers as presence-idonly.browser.cjs:
// REST and SignalR are the real ones of tests/IPop.ChatApiHost; only sign-in and unrelated modules are stubbed.
// Proves: what is sent while the hubs are down shows in the open room without a click, older rows stay, the other room gets its
// unread count, a status that moved meanwhile shows, the room list is read once, and a room picked right after keeps its own messages.
// The first try after a drop fails here (the hubs are still down), so the tab waits its random 1 to 8 s; the first wait allows for that.
// Run: BASE=http://127.0.0.1:5173 CHAT_API=http://127.0.0.1:5295 node tests/chat-reconnect.browser.cjs   (CHROME=<path> optional)
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const BASE = process.env.BASE || 'http://127.0.0.1:5173', API = process.env.CHAT_API;
if (!API) { console.error('CHAT_API is not set (start tests/IPop.ChatApiHost and pass its URL)'); process.exit(2); }
const closed = e => /Target page, context or browser has been closed|Target closed|has been closed/i.test(String(e && e.message));

(async () => {
  const users = await (await fetch(API + '/__test/users')).json(), U = nik => users.find(u => u.nik === nik);
  const ME = U('ME-1'), RATNA = U('19-0100'), EKA = U('19-0501');
  const as = (u, path, body) => fetch(API + path, { method: body ? 'POST' : 'GET', headers: { authorization: 'Bearer test.' + u.nik, 'content-type': 'application/json' }, body: body && JSON.stringify(body) })
    .then(async x => { assert.ok(x.ok, `${path} ${x.status}`); return x.json().catch(() => null); });
  const rooms = async tab => (await as(ME, `/api/chat/rooms?tab=${tab}&pageSize=50`)).items;
  const dm = (await rooms('direct')).find(r => r.recipientUserId === RATNA.id), group = (await rooms('groups')).find(r => r.name === 'Line 2 Daily');
  const say = (u, room, content) => as(u, `/api/chat/rooms/${room.id}/messages`, { content, idempotencyKey: crypto.randomUUID(), type: 'text' });

  const browser = await chromium.launch(process.env.CHROME ? { executablePath: process.env.CHROME } : {});
  const ctx = await browser.newContext({ viewport: { width: 1440, height: 900 }, serviceWorkers: 'block' });
  await ctx.addInitScript(() => { try { localStorage.setItem('ipop-theme', 'light'); localStorage.setItem('ipop.refresh', 'r'); } catch {} });
  const page = await ctx.newPage(), errors = [], asked = [], open = new Set();
  let down = false;
  page.on('pageerror', e => errors.push(e.message));
  await page.route(/\/appsettings[^/]*\.json/, r => r.fulfill({ contentType: 'application/json', body: JSON.stringify({ ApiBase: API }) }));
  await page.route(API + '/**', async r => {
    try {
      const req = r.request(), u = new URL(req.url()), p = u.pathname;
      const json = body => r.fulfill({ contentType: 'application/json', headers: { 'access-control-allow-origin': '*' }, body: JSON.stringify(body) });
      if (req.method() === 'OPTIONS') return await r.fallback();
      if (p.startsWith('/hubs/')) return await (down ? r.abort() : r.continue());
      if (p === '/api/auth/refresh') return await json({ accessToken: 'test.' + ME.nik, refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: false });
      if (p === '/api/directory/me') return await json({ nik: ME.nik, name: ME.name, department: 'ICT', email: ME.email, status: 'online', roles: ['Employee'], userId: ME.id });
      if (p === '/api/me/permissions') return await json(['chat.read', 'chat.write', 'directory.read']);
      if (/^\/api\/(chat|presence|photos)/.test(p)) { asked.push(p + u.search); return await r.fulfill({ response: await r.fetch() }); }
      if (/^\/api\/(notifications|badges|calls|mail|calendar|directory|news|tickets|hub|search|projects|notes)/.test(p)) return await json(p.includes('badge') || p.endsWith('/unread') ? { count: 0 } : []);
      return await r.fulfill({ status: 404, contentType: 'application/json', headers: { 'access-control-allow-origin': '*' }, body: '{}' });
    } catch (e) { if (!closed(e)) errors.push(`route ${r.request().url()}: ${e.message}`); }
  });
  await page.routeWebSocket(/\/hubs\//, ws => {
    const server = ws.connectToServer(), drop = () => { open.delete(drop); ws.close({ code: 1001 }); server.close({ code: 1001 }); };
    open.add(drop);
    ws.onMessage(m => server.send(m)); server.onMessage(m => ws.send(m));
    ws.onClose((c, why) => { open.delete(drop); server.close({ code: c, reason: why }); });
    server.onClose((c, why) => { open.delete(drop); ws.close({ code: c, reason: why }); });
  });

  await as(RATNA, '/api/presence/beat', { idle: false, device: 't' });
  await as(RATNA, '/api/presence/status', { status: null });
  await page.goto(BASE + '/chat');
  await page.waitForSelector('.compose-btn', { timeout: 90000 });
  await page.click('.tut-x', { timeout: 3000 }).catch(() => {});
  const row = r => `.room-item:has(.room-name:text-is("${r === dm ? 'Ratna Wulandari' : 'Line 2 Daily'}"))`;
  await page.click(row(dm));
  const thread = text => page.locator('.msg-inner, .bubble').filter({ hasText: text }).first();
  await thread('Yes, sent at 8.').waitFor({ timeout: 15000 });
  const live = 'live ' + Date.now();                                    // the hub is up and subscribed: a pushed message arrives
  await say(RATNA, dm, live); await thread(live).waitFor({ timeout: 15000 });

  down = true; for (const drop of [...open]) drop();
  const inOpenRoom = 'while down ' + Date.now(), elsewhere = 'elsewhere ' + Date.now();
  await say(RATNA, dm, inOpenRoom); await say(EKA, group, elsewhere);
  await as(RATNA, '/api/presence/status', { status: 'busy' });
  await page.waitForTimeout(300);
  assert.equal(await thread(inOpenRoom).count(), 0, 'nothing is pushed while the hubs are down');
  asked.length = 0; down = false;

  await thread(inOpenRoom).waitFor({ timeout: 20000 });
  await thread('Yes, sent at 8.').waitFor({ timeout: 1000 });           // merged, not replaced
  await page.waitForSelector(`${row(group)}:has-text("${elsewhere}") .room-unread-pill`, { timeout: 5000 });
  await page.waitForSelector(`${row(dm)} .presence-dot.busy`, { timeout: 5000 });
  await page.waitForSelector('.conv-header .busy', { timeout: 5000 });
  const after = 'after ' + Date.now();                                  // subscribed again
  await say(RATNA, dm, after); await thread(after).waitFor({ timeout: 5000 });
  // Once up to the messages of the open room. Marking those read then tells every tab of mine to re-read the list, drop or not.
  const resync = asked.slice(0, asked.findIndex(u => u.includes('/messages?page=1')));
  assert.equal(resync.filter(u => u.includes('/api/chat/rooms?tab=direct')).length, 1, `room list read once (${asked.join(' ')})`);

  // Again, and another room is picked the moment the tab is back, while its reads are on their way.
  down = true; for (const drop of [...open]) drop(); asked.length = 0; down = false;
  await page.waitForRequest(r => r.url().includes('/api/chat/rooms?tab=direct'), { timeout: 20000 });
  await page.click(row(group));
  await thread(elsewhere).waitFor({ timeout: 15000 });
  await page.waitForTimeout(1500);
  assert.equal(await thread(after).count(), 0, 'the room left behind never lands in the one just picked');
  await as(RATNA, '/api/presence/status', { status: null });

  assert.deepEqual(errors, [], 'no page errors');
  await page.unrouteAll({ behavior: 'ignoreErrors' });
  await browser.close();
  console.log('ok   chat after a drop: missed message, unread and status show by themselves; list read once; the next room stays clean');
})().catch(e => { console.error('FAIL', e.message); process.exit(1); });
process.on('unhandledRejection', e => { if (closed(e)) return; console.error('FAIL (unhandled)', e && e.message); process.exit(1); });
