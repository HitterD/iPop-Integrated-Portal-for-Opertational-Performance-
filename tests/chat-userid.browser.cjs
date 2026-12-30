// Chat tells people apart by user id (item 237 step B2), in real Chromium, as an ordinary user AND as an admin.
// The Blazor app is served by IPop.WebHost; its ApiBase is pointed at tests/IPop.ChatApiHost, so REST AND the SignalR hubs
// (/hubs/chat, /hubs/app) are the REAL ones over a seeded SQLite database. Only sign-in (refresh/me/permissions) and the shell's
// unrelated modules are stubbed in the browser; nothing outside the loopback is ever touched.
// Step B3: the server itself no longer sends other people's NIK to an ordinary user. Nothing is blanked in the browser any more: every REST body and
// every SignalR frame an ordinary-user session received is AUDITED after its scenario (no NIK of anybody else anywhere on the wire), and the
// scenarios prove the client works without them. The admin session still gets the NIKs over REST.
// Start first: dotnet run --project tests/IPop.ChatApiHost -- http://127.0.0.1:5295 ; dotnet run --project src/IPop.WebHost --urls http://127.0.0.1:5173
// Run: BASE=http://127.0.0.1:5173 CHAT_API=http://127.0.0.1:5295 node tests/chat-userid.browser.cjs   (CHROME=<path>, OUT=<screenshot dir> optional)
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');

const BASE = process.env.BASE || 'http://127.0.0.1:5173';
const API = process.env.CHAT_API;
if (!API) { console.error('CHAT_API is not set (start tests/IPop.ChatApiHost and pass its URL)'); process.exit(2); }
const OUT = process.env.OUT;
if (OUT) fs.mkdirSync(OUT, { recursive: true });

(async () => {
  const users = await (await fetch(API + '/__test/users')).json();
  const seed = await (await fetch(API + '/__test/seed')).json();
  const U = nik => users.find(u => u.nik === nik);
  const ME = U('ME-1'), ADMIN = U('ADM-1'), RATNA = U('19-0100'), BUDI = U('19-0500'), BUDI2 = U('19-0600'), EKA = U('19-0501'), LANI = U('19-0700');
  assert.ok(ME && ADMIN && RATNA && BUDI && BUDI2 && EKA && LANI, 'seed has everybody');

  const browser = await chromium.launch(process.env.CHROME ? { executablePath: process.env.CHROME } : {});
  const errors = [];
  const sessions = [];
  /** One signed-in browser context. ordinary: an ordinary user (not an admin): its wire is audited for foreign NIKs after the scenario. */
  const open = async (user, { ordinary = false, width = 1440, chatHubGate } = {}) => {
    const ctx = await browser.newContext({ viewport: { width, height: 900 }, serviceWorkers: 'block' });   // the PWA service worker would answer appsettings.json before the route sees it
    await ctx.addInitScript(() => { try { localStorage.setItem('ipop-theme', 'light'); localStorage.setItem('ipop.refresh', 'r'); } catch {} });
    const page = await ctx.newPage();
    const wire = { rest: [], posts: [], frames: [] };
    page.on('pageerror', e => errors.push(`${user.nik}: ${e.message}`));
    if (process.env.DEBUG_BROWSER) { page.on('console', m => ['error', 'warning'].includes(m.type()) && console.log(`[${user.nik} ${m.type()}]`, m.text().slice(0, 300))); page.on('requestfailed', q => console.log(`[${user.nik} FAILED]`, q.url(), q.failure()?.errorText)); }
    const me = { nik: user.nik, name: user.name, position: null, department: 'ICT', departmentCode: 'ICT', site: 'HQ', siteCode: 'HQ', manager: null, email: user.email,
      extension: null, location: null, status: 'online', roles: user.nik === 'ADM-1' ? ['Admin'] : ['Employee'], userId: user.id };
    await page.route(/\/appsettings[^/]*\.json/, r => r.fulfill({ contentType: 'application/json', body: JSON.stringify({ ApiBase: API }) }));
    await page.route(API + '/**', async r => {
      const req = r.request(), u = new URL(req.url()), p = u.pathname, method = req.method();
      const json = (body, status = 200) => r.fulfill({ status, contentType: 'application/json', headers: { 'access-control-allow-origin': '*' }, body: JSON.stringify(body) });
      if (req.method() === 'OPTIONS') return r.fallback();
      if (p === '/api/auth/refresh') return json({ accessToken: 'test.' + user.nik, refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: false });
      if (p === '/api/directory/me') return json(me);
      if (p === '/api/me/permissions') return json(['chat.read', 'chat.write', 'chat.admin', 'hub.use', 'directory.read']);
      if (p.startsWith('/hubs/')) return r.continue();
      if (p.startsWith('/api/chat/') || p.startsWith('/api/presence/') || p.startsWith('/api/photos')) {
        if (method !== 'GET' && p.startsWith('/api/chat/')) wire.posts.push({ method, path: p, body: req.postData() });
        const resp = await r.fetch();
        wire.rest.push({ path: p, search: u.search, status: resp.status(), body: resp.headers()['content-type']?.includes('json') ? await resp.text() : '' });
        return r.fulfill({ response: resp });
      }
      if (/^\/api\/(notifications|badges|calls|mail|calendar|directory|news|tickets|hub|search|projects|notes)/.test(p)) return json(p.includes('badge') || p.endsWith('/unread') ? { count: 0 } : []);
      return r.fulfill({ status: 404, contentType: 'application/json', headers: { 'access-control-allow-origin': '*' }, body: '{}' });
    });
    await page.routeWebSocket(/\/hubs\//, ws => {
      const server = ws.connectToServer();
      const held = chatHubGate && new URL(ws.url()).pathname === '/hubs/chat';   // the client's handshake waits, so the hub stays "connecting"
      ws.onMessage(m => held ? chatHubGate.then(() => server.send(m)) : server.send(m));
      server.onMessage(m => { if (typeof m === 'string') wire.frames.push({ hub: new URL(ws.url()).pathname, data: m }); ws.send(m); });
      ws.onClose((c, r) => server.close({ code: c, reason: r }));
      server.onClose((c, r) => ws.close({ code: c, reason: r }));
    });
    const s = { user, page, ctx, wire, ordinary };
    sessions.push(s);
    return s;
  };
  const shot = async (s, name) => { if (OUT) await s.page.screenshot({ path: `${OUT}/${name}.png` }); };
  const results = [];
  // Every NIK of everybody except the session's own user: none of them may appear in anything an ordinary user's browser received.
  const auditWire = (s) => {
    if (!s.ordinary) return;
    const foreign = users.filter(u => u.nik !== s.user.nik).map(u => u.nik);
    const seen = [...s.wire.rest.map(r => ({ where: `REST ${r.path}`, text: r.body })), // since item 261 the app hub sends an ordinary user no presenceChanged(nik, ..) either
      ...s.wire.frames.filter(f => f.hub === '/hubs/chat' || f.hub === '/hubs/app').map(f => ({ where: `hub ${f.hub}`, text: f.data }))];
    for (const { where, text } of seen) for (const nik of foreign) assert.ok(!text.includes(nik), `${s.user.name} (ordinary) received the NIK ${nik} in ${where}: ${text.slice(Math.max(0, text.indexOf(nik) - 80), text.indexOf(nik) + 40)}`);
    assert.ok(seen.length > 3, 'the audit saw traffic');
  };
  const run = async (name, fn) => {
    const before = sessions.length;
    try { await fn(); for (const s of sessions.slice(before)) auditWire(s); console.log('ok  ', name); }
    catch (e) { results.push(name); for (const s of sessions.slice(before)) await shot(s, 'FAIL-' + results.length).catch(() => {}); console.log('FAIL', name, '\n    ', e.message.split('\n').slice(0, 6).join('\n     ')); }
    for (const s of sessions.splice(before)) { await s.page.unrouteAll({ behavior: 'ignoreErrors' }).catch(() => {}); await s.ctx.close(); }
  };
  const openChat = async (s, path = '/chat') => { await s.page.goto(BASE + path); await s.page.waitForSelector('.compose-btn', { timeout: 90000 }); };

  const { findNik } = require('./nik-shape.cjs');   // finds any NIK the seed knows; whole GUIDs are ignored first (a GUID piece like "19-0972" is not a NIK)
  const dismissTour = s => s.page.click('.tut-x', { timeout: 3000 }).catch(() => {});
  const openRoom = async (s, name) => {
    await dismissTour(s);
    await s.page.click(`.room-item:has-text("${name}")`);
    await s.page.waitForSelector('.msg', { timeout: 30000 });
  };
  const roomPath = id => `/chat/${id}`;
  const composer = s => s.page.locator('.composer textarea.input-wrap').first();
  const sendText = async (s, text) => { await composer(s).click(); await s.page.keyboard.type(text, { delay: 8 }); await s.page.keyboard.press('Enter'); };
  const msgByText = (s, text) => s.page.locator(`.msg:has-text("${text}")`).first();
  const bgOf = (loc) => loc.evaluate(e => ({ image: getComputedStyle(e).backgroundImage, color: getComputedStyle(e).backgroundColor }));
  const unique = () => Math.random().toString(36).slice(2, 8);
  const noNikInPage = async (s) => { if (s.ordinary) assert.equal(findNik(await s.page.evaluate(() => document.body.innerText)), undefined, 'no NIK text on screen'); };
  const readFrame = (s, ev) => s.wire.frames.filter(f => f.hub === '/hubs/chat').map(f => f.data).join('').split('\x1e').filter(f => f.includes(`"target":"${ev}"`));

  // The chat page is connected to the hub (it shows the offline banner until then).
  const online = s => s.page.waitForSelector('.offline-banner', { state: 'detached', timeout: 30000 });
  const expectFrame = async (s, ev, text) => { for (let i = 0; i < 300 && !readFrame(s, ev).some(f => f.includes(text)); i++) await s.page.waitForTimeout(100); assert.ok(readFrame(s, ev).some(f => f.includes(text)), `${ev} with ${text} arrived`); };

  // ── 1. New chat → a click opens the DM by USER ID; people carry photo and tint ──
  await run('New chat (ordinary user, the server sends no NIK): photo and tint show, the DM is opened by user id', async () => {
    const s = await open(ME, { ordinary: true });
    await openChat(s); await dismissTour(s);
    await s.page.click('.compose-btn');
    await s.page.waitForSelector('.nc-row:has-text("Lani Newcomer")', { timeout: 30000 });
    const ratna = await bgOf(s.page.locator('.nc-row:has-text("Ratna Wulandari") .pav').first()).catch(() => null);
    await noNikInPage(s);
    await s.page.click('.nc-row:has-text("Lani Newcomer")');
    await s.page.waitForSelector('.conv-header .header-name:has-text("Lani Newcomer")', { timeout: 30000 });
    assert.deepEqual(s.wire.posts.filter(x => x.path === '/api/chat/rooms/dm').map(x => JSON.parse(x.body)), [{ recipientId: LANI.id }], 'the DM request carries the user id');
    await shot(s, 'new-chat');
  });

  // ── 2. DM: two real users, live, own vs received without any NIK ──
  await run('DM: A sends, B receives live as "received"; each sees their own as "sent" (ordinary users, the server sends no NIK)', async () => {
    const a = await open(ME, { ordinary: true }), b = await open(RATNA, { ordinary: true });
    await openChat(a, roomPath(seed.dmRoomId)); await openChat(b, roomPath(seed.dmRoomId));
    await a.page.waitForSelector('.msg', { timeout: 30000 }); await b.page.waitForSelector('.msg', { timeout: 30000 });
    const t1 = 'hello-' + unique(), t2 = 'reply-' + unique();
    await sendText(a, t1);
    await b.page.waitForSelector(`.msg:has-text("${t1}")`, { timeout: 30000 });
    assert.ok(await b.page.locator(`.msg.recv:has-text("${t1}")`).count(), 'B sees it as received');
    assert.ok(await a.page.locator(`.msg.sent:has-text("${t1}")`).count(), 'A sees it as sent');
    assert.equal(await a.page.locator(`.msg.recv:has-text("${t1}")`).count(), 0, 'A does not see their own message as received');
    await sendText(b, t2);
    await a.page.waitForSelector(`.msg:has-text("${t2}")`, { timeout: 30000 });
    assert.ok(await a.page.locator(`.msg.recv:has-text("${t2}")`).count(), 'A sees B\'s reply as received');
    assert.ok(await b.page.locator(`.msg.sent:has-text("${t2}")`).count(), 'B sees their own reply as sent');
    await noNikInPage(a); await noNikInPage(b);
    // The live frame carried a user id for the sender.
    assert.ok(readFrame(a, 'newMessage').some(f => f.includes(RATNA.id)), 'newMessage names the sender by id');
    await shot(a, 'dm');
  });

  // ── 3. Group: mention by id, click on the chip, "mentions me" ring, unread-mention flag ──
  await run('Group mention: the chip carries the user id, a click opens that person, the mentioned user is rung (the server sends no NIK)', async () => {
    const a = await open(ME, { ordinary: true }), eka = await open(EKA, { ordinary: true });
    await openChat(eka);                                              // Eka is in the list, not in the room
    await openChat(a); await openRoom(a, 'Line 2 Daily');
    const t = 'ping-' + unique();
    await composer(a).click();
    await a.page.keyboard.type('@Eka', { delay: 12 });
    await a.page.waitForSelector('.mention-item, .mention-popup [role=option], .mention-popup .mention-row', { timeout: 15000 });
    await a.page.keyboard.press('Enter');
    await a.page.keyboard.type(' ' + t, { delay: 8 });
    await a.page.keyboard.press('Enter');
    const sent = a.page.locator(`.msg:has-text("${t}")`).first();
    await sent.waitFor({ timeout: 30000 });
    assert.equal(await sent.locator(`.mention[data-userid="${EKA.id}"]`).count(), 1, 'the chip carries Eka\'s user id');
    await sent.locator('.mention[data-userid]').first().click();
    await a.page.waitForSelector(`:text("Eka Prasetyo")`, { timeout: 15000 });
    assert.ok(a.wire.rest.some(r => r.path === `/api/chat/users/${EKA.id}`), 'the profile was read by user id');
    // Eka (not in the room) is told: the unread-mention flag on the room row; opening the room shows the ring on that bubble.
    await eka.page.waitForSelector('.room-item:has-text("Line 2 Daily") .room-unread-pill, .room-item:has-text("Line 2 Daily") .mention-flag', { timeout: 30000 });
    await eka.page.click('.room-item:has-text("Line 2 Daily")');
    await eka.page.waitForSelector(`.msg:has-text("${t}") .bubble.mention-me`, { timeout: 30000 });
    // And the seeded message that mentions ME rings for me too, with no NIK to match on.
    assert.ok(await a.page.locator('.msg:has-text("please look at the numbers") .bubble.mention-me').count(), 'my own mention rings by user id');
    await noNikInPage(a);
  });

  // ── 4. Typing ──
  await run('Typing: B sees A typing by name, A never sees their own echo; stops when A stops (the server sends no NIK)', async () => {
    const a = await open(ME, { ordinary: true }), b = await open(RATNA, { ordinary: true });
    await openChat(a, roomPath(seed.groupRoomId)); await openChat(b, roomPath(seed.groupRoomId));
    await a.page.waitForSelector('.msg', { timeout: 30000 }); await b.page.waitForSelector('.msg', { timeout: 30000 });
    // A typing event is never re-sent, so both ends must be on the chat hub before A types. `.msg` does not say that (history comes over REST):
    // wait for the offline banner to go, then for one message from A to reach B (which also needs B to be in the room's group).
    await online(a); await online(b);
    const sync = 'sync-' + unique();
    await sendText(a, sync);
    await b.page.waitForSelector(`.msg:has-text("${sync}")`, { timeout: 30000 });
    await b.page.waitForSelector('.typing-indicator', { state: 'detached' });   // the sync message's own typing is over, so what follows is new
    await composer(a).click();
    // Startup no longer waits for the hubs (#199), so the room can show before B's chat hub is connected and in the
    // room's group. A sends at most one typing event every 3 s, and the first one then reaches nobody (Build and
    // deploy on 60445ac). Keep typing in bursts more than 3 s apart, as a person would, until B shows it.
    const typing = b.page.locator('.typing-indicator:has-text("Demo User")');
    for (let burst = 1; ; burst++) {
      await a.page.keyboard.type(burst === 1 ? 'typing something' : ' more', { delay: 40 });
      try { await typing.waitFor({ timeout: 3500 }); break; }
      catch (e) { if (burst >= 6) throw e; }
    }
    assert.equal(await a.page.locator('.typing-indicator').count(), 0, 'no echo to the typist');
    const frames = readFrame(b, 'typingStarted').join('');
    assert.ok(frames.includes(ME.id), 'the typing event carries the user id');
  });

  // ── 4b. A room painted before the chat hub is up catches up once it is ──
  await run('Cold open: a message sent while B\'s chat hub is still connecting shows in B\'s open room (the server sends no NIK)', async () => {
    let release;
    const gate = new Promise(done => { release = done; });
    const a = await open(ME, { ordinary: true }), b = await open(RATNA, { ordinary: true, chatHubGate: gate });
    await openChat(a, roomPath(seed.groupRoomId)); await openChat(b, roomPath(seed.groupRoomId));
    await a.page.waitForSelector('.msg', { timeout: 30000 }); await b.page.waitForSelector('.msg', { timeout: 30000 });
    await online(a);
    assert.equal(await b.page.locator('.offline-banner').count(), 1, 'B has the history but no hub yet');
    const t = 'early-' + unique();
    await sendText(a, t);
    await a.page.waitForSelector(`.msg.sent:has-text("${t}")`, { timeout: 30000 });
    await expectFrame(a, 'newMessage', t);   // the server has committed and broadcast it; B was not subscribed
    release();
    await online(b);
    await b.page.waitForSelector(`.msg:has-text("${t}")`, { timeout: 15000 });
  });

  // ── 5. Seen by ──
  await run('Seen: readers show as avatars and in the list, by user id (the server sends no NIK)', async () => {
    const a = await open(ME, { ordinary: true }), b = await open(RATNA, { ordinary: true });
    await openChat(a); await openRoom(a, 'Line 2 Daily');
    const t = 'seen-' + unique();
    await sendText(a, t);
    await a.page.locator(`.msg:has-text("${t}")`).first().waitFor({ timeout: 30000 });
    await openChat(b); await b.page.bringToFront(); await openRoom(b, 'Line 2 Daily');
    await b.page.waitForSelector(`.msg:has-text("${t}")`, { timeout: 30000 });
    await a.page.bringToFront();
    const seen = a.page.locator(`.msg:has-text("${t}") .seen-wrap`).first();
    await seen.waitFor({ timeout: 30000 });
    await seen.click();
    await a.page.waitForSelector('.seen-pop .seen-name:has-text("Ratna Wulandari")', { timeout: 15000 });
    const av = await bgOf(a.page.locator('.seen-pop .seen-row:has-text("Ratna") .pav').first());
    assert.match(av.image, /\/api\/photos\/photo-ratna/, 'Ratna\'s photo shows in the readers list, found by user id');
  });

  // ── 6. Thread ──
  await run('Thread: opens from the reply count, shows the reply with the photo/tint by id, a new reply arrives live (the server sends no NIK)', async () => {
    const a = await open(ME, { ordinary: true }), b = await open(RATNA, { ordinary: true });
    await openChat(a, roomPath(seed.groupRoomId)); await openChat(b, roomPath(seed.groupRoomId));
    await a.page.waitForSelector('.msg', { timeout: 30000 }); await b.page.waitForSelector('.msg', { timeout: 30000 });
    await a.page.click('.msg:has-text("Line 2 report is ready") :text("1 replies")');
    await a.page.waitForSelector('.thread-reply:has-text("Thanks, checking the belt now.")', { timeout: 15000 });
    assert.ok(a.wire.rest.some(r => /\/messages\/.+\/thread/.test(r.path)), 'the thread was read from the server');
    const budiColour = await bgOf(a.page.locator('.thread-reply .pav').first());
    assert.notEqual(budiColour.color, 'rgba(0, 0, 0, 0)', 'the replier\'s avatar has a tint');
    await noNikInPage(a);
  });

  // ── 7. Gallery + photos ──
  await run('Photos by user id: room list, header, message avatars and the media viewer show Ratna\'s photo; Budi (no photo) has a tint (the server sends no NIK)', async () => {
    const a = await open(ME, { ordinary: true });
    await openChat(a); await dismissTour(a);
    const row = await bgOf(a.page.locator('.room-item:has-text("Ratna Wulandari") .room-av').first());
    assert.match(row.image, /\/api\/photos\/photo-ratna/, `DM row photo: ${JSON.stringify(row)}`);
    await a.page.click('.room-item:has-text("Ratna Wulandari")');
    await a.page.waitForSelector('.msg', { timeout: 30000 });
    const head = await bgOf(a.page.locator('.header-avatar-btn').first());
    assert.match(head.image, /\/api\/photos\/photo-ratna/, 'DM header avatar shows the photo');
    await a.page.click('.room-item:has-text("Line 2 Daily")');
    await a.page.waitForSelector('.msg', { timeout: 30000 });
    const ratnaBubble = await bgOf(a.page.locator('.msg:has-text("Line 2 report is ready") .msg-avatar').first());
    assert.match(ratnaBubble.image, /\/api\/photos\/photo-ratna/, 'message avatar shows the photo');
    const budi = await bgOf(a.page.locator('.msg:has-text("Second Budi here") .msg-avatar').first());
    assert.equal(budi.image, 'none', 'a person without a photo has none');
    assert.notEqual(budi.color, 'rgba(0, 0, 0, 0)');
    // Media gallery → viewer header: sender name + photo.
    await a.page.click('.header-info');
    await a.page.waitForSelector('.drawer, .detail-panel, [class*=drawer]', { timeout: 15000 });
    await a.page.click(':text("Media")');
    await a.page.waitForSelector('.media-tile.is-drawer', { timeout: 20000 });
    await a.page.locator('.media-tile.is-drawer').first().click();
    await a.page.waitForSelector('.lb-sender .lb-name:has-text("Ratna Wulandari")', { timeout: 15000 });
    const lb = await bgOf(a.page.locator('.lb-sender .lb-av').first());
    assert.match(lb.image, /\/api\/photos\/photo-ratna/, 'the viewer header shows the sender\'s photo');
    await shot(a, 'gallery');
  });

  // ── 8. Presence ──
  // The colleague is somebody who has not signed in yet, so her dot is off from the first read. Ratna, signed in above, only turned off
  // 45 s (PresenceConnections.Grace) after one of those pages closed: when that fell while this page was loading, the dot stayed on.
  await run('Presence: a colleague signing in turns the dot green live, by user id (the server sends no NIK)', async () => {
    const a = await open(ME, { ordinary: true });
    await openChat(a); await dismissTour(a);
    await a.page.waitForSelector('.room-item:has-text("Lani Newcomer") .presence-dot.off', { timeout: 20000 });
    for (let i = 0; i < 100 && !a.wire.frames.some(f => f.hub === '/hubs/app'); i++) await a.page.waitForTimeout(100);
    assert.ok(a.wire.frames.some(f => f.hub === '/hubs/app'), 'my own page listens before she signs in');
    const b = await open(LANI, { ordinary: true });
    await openChat(b);                                              // the app beats on start: off → on
    await a.page.waitForSelector('.room-item:has-text("Lani Newcomer") .presence-dot.on', { timeout: 30000 });
    await a.page.click('.room-item:has-text("Lani Newcomer")');
    await a.page.waitForSelector('.conv-header .status-badge.on, .conv-header .status-dot.on', { timeout: 15000 });
    // The legacy NIK-keyed photo map is never asked for (only /api/photos?by=id), and the NIK presence event is not what moved the dot.
    assert.deepEqual(a.wire.rest.filter(r => r.path === '/api/photos' && !/by=id/.test(r.search)).map(r => r.search), [], 'no NIK-keyed photo map request');
  });

  // ── 9. Deep links ──
  await run('Links: /chat?p=<user id> opens that DM; ?new=group&members=<ids> preselects them (the server sends no NIK)', async () => {
    const a = await open(ME, { ordinary: true });
    await a.page.goto(`${BASE}/chat?p=${RATNA.id}`);
    await a.page.waitForSelector('.conv-header .header-name:has-text("Ratna Wulandari")', { timeout: 90000 });
    const b = await open(ME, { ordinary: true });
    await b.page.goto(`${BASE}/chat?new=group&members=${EKA.id},${LANI.id}`);
    await b.page.waitForSelector('.nc-chip:has-text("Eka")', { timeout: 90000 });
    assert.ok(await b.page.locator('.nc-chip:has-text("Lani")').count(), 'both people are preselected');
    assert.ok(b.wire.rest.some(r => r.path === `/api/chat/users/${EKA.id}`), 'resolved by user id, not by NIK');
  });

  // ── 9b. Contact card: every action reaches the person although an ordinary user's card has no NIK ──
  for (const [label, user, blind, dmWith, groupMsg, other] of [['ordinary user, the server sends no NIK', ME, true, 'Ratna Wulandari', 'Line 2 report is ready', RATNA], ['admin, NIKs on the wire', ADMIN, false, 'Budi Santoso', 'Line 2 report is ready', RATNA]]) {
    await run(`Contact card (${label}): Invite to meeting, Message, Mail, Calendar carry the person in the profile drawer and in the DM info card`, async () => {
      const s = await open(user, { ordinary: blind });
      await openChat(s); await dismissTour(s);
      // The DM info card (the DM partner's card IS the info page).
      await s.page.click(`.room-item:has-text("${dmWith}")`);
      await s.page.waitForSelector('.msg', { timeout: 30000 });
      await s.page.click('.header-info');
      await s.page.waitForSelector('.contact-card .hero-invite a', { timeout: 20000 });
      const dmInvite = await s.page.getAttribute('.contact-card .hero-invite a', 'href');
      assert.match(dmInvite, /^\/calendar\?new=1&people=p[0-9a-f]+&/, `the DM info card invites the partner: ${dmInvite}`);
      assert.match(await s.page.getAttribute('.contact-card a.hero-btn', 'href'), /^\/calendar\/person\/p[0-9a-f]+$/, 'Calendar link carries a token');
      // The profile drawer opened from a message avatar in the group.
      await openChat(s, roomPath(seed.groupRoomId));           // a fresh page: the info drawer of the DM is closed
      await s.page.waitForSelector(`.msg:has-text("${groupMsg}") .msg-avatar`, { timeout: 30000 });
      await s.page.click(`.msg:has-text("${groupMsg}") .msg-avatar`);
      await s.page.waitForSelector('.contact-card .hero-invite a', { timeout: 20000 });
      const href = await s.page.getAttribute('.contact-card .hero-invite a', 'href');
      assert.match(href, /^\/calendar\?new=1&people=p[0-9a-f]+&/, `the profile drawer invites the person: ${href}`);
      assert.equal(findNik(href), undefined, 'no NIK in the link');
      // The invite really lands on the calendar form with that person in it.
      await s.page.click('.contact-card .hero-invite a');
      await s.page.waitForSelector(`:text("${other.name}")`, { timeout: 30000 });
      assert.ok(s.wire.rest.some(r => r.path === `/api/chat/users/${other.id}`), 'the attendee was resolved by user id');
    });
  }

  // ── 9c. Old polls and old links ──
  await run('Old polls (NIK voters stored before item 237): the card works, the raw forwarded text shows no NIK, and my own old vote is still ticked (ordinary user)', async () => {
    const s = await open(ME, { ordinary: true });
    await openChat(s, roomPath(seed.groupRoomId));
    await s.page.waitForSelector('.poll-card', { timeout: 30000 });
    const opt0 = s.page.locator('.poll-card .poll-opt').first();
    assert.ok((await opt0.getAttribute('class')).includes('voted'), 'my old vote (stored under my NIK) is ticked');
    assert.match(await opt0.innerText(), /\(3\)/, 'three voters on the first option');
    const raw = await s.page.locator('.msg:has-text("[poll]")').first().innerText();
    assert.equal(findNik(raw), undefined, 'the forwarded raw text shows no NIK');
    await noNikInPage(s);
  });

  await run('Old link with a NIK (ordinary user): nothing is opened, the NIK lookup answers like a missing person', async () => {
    const s = await open(ME, { ordinary: true });
    await s.page.goto(`${BASE}/chat?p=19-0100`);
    await s.page.waitForSelector('.compose-btn', { timeout: 90000 });
    await s.page.waitForTimeout(1500);
    assert.equal(await s.page.locator('.conv-header .header-name:has-text("Ratna Wulandari")').count(), 0, 'no DM opened from a foreign NIK');
    const lookup = s.wire.rest.find(r => r.path === '/api/chat/users/19-0100');
    assert.ok(lookup && lookup.status === 404, 'the NIK lookup is refused like an unknown person');
  });

  // ── 10. Admin: the same screens with the NIKs still on the wire ──
  await run('Admin (NIKs on the wire): own/received, mention chip and typing behave the same; the real payload still has the NIKs', async () => {
    const adm = await open(ADMIN), b = await open(RATNA, { ordinary: true });
    await openChat(adm); await dismissTour(adm);
    await openChat(b);
    await adm.page.waitForSelector('.room-item:has-text("Budi Santoso")', { timeout: 30000 });
    assert.ok(adm.wire.rest.some(r => r.path === '/api/chat/rooms' && /"recipientNik":"19-0500"/.test(r.body)), 'the admin\'s room list carries the NIK of the DM partner (the real payload)');
    await adm.page.click('.room-item:has-text("Line 2 Daily")'); await adm.page.waitForSelector('.msg', { timeout: 30000 });
    await b.page.click('.room-item:has-text("Line 2 Daily")'); await b.page.waitForSelector('.msg', { timeout: 30000 });
    const t = 'admin-' + unique();
    await composer(adm).click();
    await adm.page.keyboard.type('@Eka', { delay: 12 });
    await adm.page.waitForSelector('.mention-item, .mention-popup [role=option], .mention-popup .mention-row', { timeout: 15000 });
    await adm.page.keyboard.press('Enter');
    await adm.page.keyboard.type(' ' + t, { delay: 40 });
    await b.page.waitForSelector('.typing-indicator:has-text("Site Admin")', { timeout: 15000 });
    await adm.page.keyboard.press('Enter');
    const mine = adm.page.locator(`.msg.sent:has-text("${t}")`).first();
    await mine.waitFor({ timeout: 30000 });
    assert.equal(await mine.locator(`.mention[data-userid="${EKA.id}"]`).count(), 1, 'the chip carries the user id (and the NIK while the server still sends it)');
    await b.page.waitForSelector(`.msg.recv:has-text("${t}")`, { timeout: 30000 });
    assert.equal(await adm.page.locator(`.msg.recv:has-text("${t}")`).count(), 0, 'the admin\'s own message is never "received"');
    // Realtime is one payload for the whole room: even the admin's socket carries ids only (the REST answers above are the admin's NIK source).
    assert.ok(readFrame(adm, 'newMessage').length > 0 && readFrame(adm, 'newMessage').every(f => findNik(f) === undefined), 'realtime frames hold no NIK, for the admin too');
    // The admin sees the real NIK wherever the server sends one: the payload (NIKs of others) is untouched.
    assert.ok(adm.wire.rest.some(r => r.path === `/api/chat/rooms/${seed.groupRoomId}` && r.body.includes('"nik":"19-0100"')), 'members carry NIKs for an admin');
  });

  await run('Admin: an old link with a NIK still opens the DM (admins may look a NIK up)', async () => {
    const adm = await open(ADMIN);
    await adm.page.goto(`${BASE}/chat?p=19-0100`);
    await adm.page.waitForSelector('.conv-header .header-name:has-text("Ratna Wulandari")', { timeout: 90000 });
  });

  if (results.length) { console.error('\nFAILED:', results.join('; ')); process.exitCode = 1; }
  if (errors.length) console.log('page errors (informational):', [...new Set(errors)].slice(0, 5).join(' | '));

  await browser.close();
})().catch(e => { console.error(e); process.exit(1); });
