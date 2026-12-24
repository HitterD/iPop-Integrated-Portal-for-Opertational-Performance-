// The chat on screen is always the one picked last, and nothing that answers late lands on it. Real Chromium, real clicks, taps
// and keys over the real Chat API (tests/IPop.ChatApiHost); a slow answer is a request the test holds and releases out of order.
// Same setup as chat-phone-reopen.browser.cjs: sign-in and the shell's other modules are stubbed, nothing leaves the loopback.
// Run: BASE=http://127.0.0.1:5173 CHAT_API=http://127.0.0.1:5295 node tests/chat-stale-load.browser.cjs   (CHROME=<path>, ONLY=<text> optional)
const { chromium } = require('playwright');
const assert = require('node:assert/strict');

const BASE = process.env.BASE || 'http://127.0.0.1:5173';
const API = process.env.CHAT_API;
if (!API) { console.error('CHAT_API is not set (start tests/IPop.ChatApiHost and pass its URL)'); process.exit(2); }
const RUN = Math.random().toString(36).slice(2, 6);   // groups made by this run: names stay unique against a host that is kept running
const RATNA_NAME = 'Ratna Wulandari', BUDI_NAME = 'Budi Santoso', GROUP = 'Line 2 Daily', OTHER = 'Crew ' + RUN, SPARE = 'Spare ' + RUN;

(async () => {
  const users = await (await fetch(API + '/__test/users')).json();
  const seed = await (await fetch(API + '/__test/seed')).json();
  const U = nik => users.find(u => u.nik === nik);
  const ME = U('ME-1'), RATNA = U('19-0100'), BUDI = U('19-0500'), EKA = U('19-0501');
  const api = async (method, url, body, who = ME) => {
    const r = await fetch(API + url, { method, headers: { authorization: 'Bearer test.' + who.nik, 'content-type': 'application/json' }, body: body && JSON.stringify(body) });
    assert.ok(r.ok, `${method} ${url}: ${r.status}`);
    return r.json().catch(() => null);
  };
  const msg = (content, type = 'text') => ({ content, type, idempotencyKey: crypto.randomUUID() });
  const send = async (room, content, who = ME) => (await api('POST', `/api/chat/rooms/${room}/messages`, msg(content), who)).message;
  const history = async id => (await api('GET', `/api/chat/rooms/${id}/messages?pageSize=50`)).items;
  const DM = seed.dmRoomId, GRP = seed.groupRoomId;
  const budiDm = (await api('POST', '/api/chat/rooms/dm', { recipientId: BUDI.id })).id;
  await send(budiDm, 'budi-only');
  const crew = (await api('POST', '/api/chat/rooms/group', { name: OTHER, memberIds: [RATNA.id, BUDI.id] })).id;
  await send(crew, 'crew hello');

  const browser = await chromium.launch({ args: ['--use-fake-ui-for-media-stream', '--use-fake-device-for-media-stream'], ...(process.env.CHROME ? { executablePath: process.env.CHROME } : {}) });
  const errors = [], sessions = [], failed = [];
  const sleep = ms => new Promise(r => setTimeout(r, ms));

  const open = async ({ phone = false } = {}) => {
    const ctx = await browser.newContext({ viewport: phone ? { width: 390, height: 844 } : { width: 1920, height: 1080 }, serviceWorkers: 'block', hasTouch: phone, isMobile: phone, permissions: ['microphone'] });
    await ctx.addInitScript(nik => { try { localStorage.setItem('ipop.refresh', 'r'); localStorage.setItem('onboarded@' + nik, '1'); } catch {} }, ME.nik);
    const page = await ctx.newPage();
    page.on('pageerror', e => errors.push(e.message));
    page.on('console', m => { if (m.type() === 'error' && /Unhandled exception/i.test(m.text())) errors.push(m.text().slice(0, 400)); });
    const me = { nik: ME.nik, name: ME.name, position: null, department: 'ICT', departmentCode: 'ICT', site: 'HQ', siteCode: 'HQ', manager: null, email: ME.email,
      extension: null, location: null, status: 'online', roles: ['Employee'], userId: ME.id };
    // holds: requests kept waiting; stubs: fixed answers by path; asked: every API request seen; hits: what Ctrl+K finds.
    const s = { page, ctx, holds: [], stubs: {}, asked: [], hits: [] };
    await page.route(/\/appsettings[^/]*\.json/, r => r.fulfill({ contentType: 'application/json', body: JSON.stringify({ ApiBase: API }) }));
    await page.route(API + '/**', async r => {
      const req = r.request(), url = new URL(req.url()), p = url.pathname;
      const json = (body, status = 200) => r.fulfill({ status, contentType: 'application/json', headers: { 'access-control-allow-origin': '*' }, body: JSON.stringify(body) });
      if (req.method() === 'OPTIONS') return r.fallback();
      s.asked.push(`${req.method()} ${p}${url.search}`);
      const held = s.holds.find(h => h.method === req.method() && h.path === p && (!h.when || h.when(url)) && !(h.once && h.count));
      if (held) { held.count++; await held.until; if (held.reply !== undefined) return json(held.reply, held.status); }
      if (s.stubs[p] !== undefined) return json(s.stubs[p]);
      if (p === '/api/auth/refresh') return json({ accessToken: 'test.' + ME.nik, refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: false });
      if (p === '/api/directory/me') return json(me);
      if (p === '/api/me/ui-prefs/notif-card') return json('dismissed');
      if (p === '/api/me/permissions') return json(['chat.read', 'chat.write', 'chat.send', 'hub.use', 'directory.read']);
      if (p === '/api/search/modules') return json([{ key: 'directory', label: 'People', icon: 'users', order: 1 }, { key: 'chat', label: 'Chat', icon: 'message-circle', order: 2 }]);
      if (p.startsWith('/api/search/modules/')) { const module = p.split('/').pop(), items = s.hits.filter(h => h.module === module);
        return json({ module, status: 'ok', items, total: items.length, page: 1, pageSize: 20, hasMore: false }); }
      if (p.startsWith('/hubs/') || p.startsWith('/api/chat') || p.startsWith('/api/presence/') || p.startsWith('/api/photos')) return r.continue();
      if (/^\/api\/(notifications|badges|calls|mail|calendar|directory|news|tickets|hub|search|projects|notes|meetings)/.test(p)) return json(p.includes('badge') || p.endsWith('/unread') ? { count: 0 } : []);
      return json({}, 404);
    });
    sessions.push(s);
    return s;
  };

  const run = async (name, fn) => {
    if (process.env.ONLY && !name.includes(process.env.ONLY)) return;
    const before = sessions.length;
    try { await fn(); console.log('ok  ', name); }
    catch (e) { failed.push(name); console.log('FAIL', name, '\n    ', e.message.split('\n').slice(0, +process.env.LINES || 8).join('\n     ')); }
    for (const s of sessions.splice(before)) { for (const h of s.holds) h.done(); await s.page.unrouteAll({ behavior: 'ignoreErrors' }).catch(() => {}); await s.ctx.close(); }
  };

  const eventually = async (fn, what, ms = 8000) => { const end = Date.now() + ms; let last; for (;;) { try { if (await fn()) return; } catch (e) { last = e; } if (Date.now() > end) assert.fail(`${what}${last ? ': ' + last.message : ''}`); await sleep(100); } };
  /// Keeps `path` waiting until release(); `reply`/`status` answer it with that instead of the server's answer.
  const hold = (s, path, { method = 'GET', reply, status = 200, once = false, when } = {}) => {
    let done; const h = { path, method, reply, status, once, when, count: 0, until: new Promise(r => done = r) };
    h.done = done;
    s.holds.push(h);
    h.wanted = () => eventually(() => h.count > 0, `never asked for ${method} ${path}`);
    h.release = async () => { s.holds.splice(s.holds.indexOf(h), 1); done(); await s.page.waitForTimeout(1500); };   // time to land
    return h;
  };
  const slowRoom = (s, id) => { const a = hold(s, `/api/chat/rooms/${id}`), b = hold(s, `/api/chat/rooms/${id}/messages`);
    return { wanted: () => b.wanted(), release: async () => { await a.release(); await b.release(); } }; };

  const path = s => new URL(s.page.url()).pathname;
  const box = s => s.page.locator('.composer textarea.input-wrap').first();
  const row = (s, name) => s.page.locator(`.room-item:has(.room-name:text-is("${name}"))`);
  const header = (s, name) => s.page.locator(`.conv-header .header-name:has-text("${name}")`);
  const click = (s, name) => row(s, name).click();
  const tap = (s, name) => row(s, name).tap();
  const link = (s, url) => s.page.evaluate(u => Blazor.navigateTo(u), url);
  const dismissTour = (s, ms = 4000) => s.page.locator('.tut-x').click({ timeout: ms }).catch(() => {});
  const openChat = async (s, p = '/chat') => {
    await s.page.goto(BASE + p);
    await s.page.waitForSelector('.room-item', { state: 'attached', timeout: 90000 });
    await s.page.waitForSelector('.offline-banner', { state: 'detached', timeout: 30000 });
    await dismissTour(s);
  };
  const shown = async (s, id, name, what) => {
    await eventually(async () => path(s) === `/chat/${id}` && await header(s, name).isVisible() && await box(s).isVisible()
      && await s.page.locator('.messages > .msg').count() > 0, `${what}: ${name} did not open (at ${path(s)})`);
    await s.page.waitForTimeout(1000);
  };
  const stays = async (s, id, name, what) => { await s.page.waitForTimeout(1000); assert.equal(path(s), `/chat/${id}`, `${what}: the page moved`); assert.ok(await header(s, name).isVisible(), `${what}: the chat changed`); };
  const person = (id, name) => ({ id, module: 'directory', title: name, url: `/chat?p=${id}`, icon: 'user', match: 'title' });
  const found = (room, id, text) => ({ id, module: 'chat', title: text, url: `/chat/${room}?jump=${id}`, icon: 'message-circle', match: 'body' });
  /// Ctrl+K, type, click the result.
  const ctrlK = async (s, hit) => {
    s.hits = [hit];
    await s.page.locator('.conv-header, .chat-empty').first().click({ position: { x: 3, y: 3 } });
    await s.page.keyboard.press('Control+k');
    await s.page.locator('.cp-backdrop input').first().waitFor();
    await s.page.keyboard.type(hit.title.slice(0, 5));
    await s.page.locator('.cp-backdrop').getByText(hit.title, { exact: false }).first().click();
  };
  /// Real clicks on the confirm button. The open info panel's backdrop lies over the dialog, so the first click only closes
  /// the panel (as it does for a user); the next one answers.
  const confirmIt = async s => {
    const yes = s.page.locator('.confirm-submit').last();
    await yes.waitFor();
    for (let i = 0; i < 3 && await yes.count(); i++) {
      await s.page.waitForTimeout(600);
      const r = await yes.boundingBox();
      await s.page.mouse.click(r.x + r.width / 2, r.y + r.height / 2);
      await s.page.waitForTimeout(400);
    }
  };
  const openInfo = async (s, name) => { await header(s, name).click(); await s.page.locator('.chat-detail-panel.on').waitFor(); };

  // ── The chat picked last wins, whichever way it was picked ──

  await run('Ctrl+K: a person found, then another chat picked before the conversation exists: it stays', async () => {
    const s = await open(); await openChat(s);
    const dm = hold(s, '/api/chat/rooms/dm', { method: 'POST' });
    await ctrlK(s, person(BUDI.id, BUDI_NAME)); await dm.wanted();
    await click(s, RATNA_NAME); await shown(s, DM, RATNA_NAME, 'picked after');
    await dm.release(); await stays(s, DM, RATNA_NAME, 'the late conversation');
  });

  await run('Ctrl+K: a person found while a chat loads opens, and the slow chat never takes over', async () => {
    const s = await open(); await openChat(s);
    const slow = slowRoom(s, GRP);
    await click(s, GROUP); await slow.wanted();
    await ctrlK(s, person(BUDI.id, BUDI_NAME)); await shown(s, budiDm, BUDI_NAME, 'the person');
    await slow.release(); await stays(s, budiDm, BUDI_NAME, 'after the slow one landed');
  });

  await run('Ctrl+K: a message found while a chat loads opens its chat', async () => {
    const message = (await history(GRP)).find(m => m.content === 'Line 2 report is ready.');
    const s = await open(); await openChat(s);
    const slow = slowRoom(s, DM);
    await click(s, RATNA_NAME); await slow.wanted();
    await ctrlK(s, found(GRP, message.id, 'Line 2 report is ready.')); await eventually(() => path(s) === `/chat/${GRP}`, 'the message\'s chat');
    await eventually(() => header(s, GROUP).isVisible(), 'its header');
    await slow.release(); assert.ok(await header(s, GROUP).isVisible(), 'the slow chat took over');
  });

  await run('Links to two people, answered in reverse order: the second one opens', async () => {
    const s = await open({ phone: true }); await openChat(s);
    const first = hold(s, `/api/chat/users/${RATNA.id}`);
    await link(s, `/chat?p=${RATNA.id}`); await first.wanted();
    await link(s, `/chat?p=${BUDI.id}`); await shown(s, budiDm, BUDI_NAME, 'the second link');
    await first.release(); await stays(s, budiDm, BUDI_NAME, 'the first answer');
  });

  await run('Notification popup "Open" while a chat loads: that chat opens and stays', async () => {
    const s = await open(); await openChat(s);
    const slow = slowRoom(s, GRP);
    await click(s, GROUP); await slow.wanted();
    await send(budiDm, 'ping from budi', BUDI);
    await s.page.locator('.ncp-card .ncp-act-btn', { hasText: 'Open' }).first().click();
    await shown(s, budiDm, BUDI_NAME, 'from the popup');
    await slow.release(); await stays(s, budiDm, BUDI_NAME, 'after the slow one landed');
  });

  await run('Notification popup "Open", then another chat before the server answered: the later pick stays', async () => {
    const s = await open(); await openChat(s);
    await click(s, GROUP); await shown(s, GRP, GROUP, 'start');
    await send(budiDm, 'ping again', BUDI);
    const read = hold(s, '/api/notifications/v1/read-by-target', { method: 'POST', once: true, reply: { updated: 0 } });
    await s.page.locator('.ncp-card .ncp-act-btn', { hasText: 'Open' }).first().click(); await read.wanted();
    await click(s, RATNA_NAME); await shown(s, DM, RATNA_NAME, 'picked after');
    await read.release(); await stays(s, DM, RATNA_NAME, 'the popup\'s late navigation');
  });

  await run('Phone: a push notification tapped while a chat loads opens its chat', async () => {
    const s = await open({ phone: true }); await openChat(s);
    const slow = slowRoom(s, DM);
    await tap(s, RATNA_NAME); await slow.wanted();
    await s.page.evaluate(u => ipop.openFromOutside(u), `/chat/${GRP}`);   // what the service worker's click message calls
    await shown(s, GRP, GROUP, 'from the notification');
    await slow.release(); await stays(s, GRP, GROUP, 'after the slow one landed');
  });

  await run('"Forwarded · from" clicked, then another chat before the server says where: it stays', async () => {
    const original = await send(GRP, 'forward-me');
    await api('POST', `/api/chat/rooms/${GRP}/messages/${original.id}/forward`, { targetRoomId: DM, idempotencyKey: crypto.randomUUID() });
    const forwarded = (await history(DM)).filter(m => m.content.includes('forward-me')).pop();
    const s = await open(); await openChat(s);
    await click(s, RATNA_NAME); await shown(s, DM, RATNA_NAME, 'start'); await dismissTour(s, 300);
    const origin = hold(s, `/api/chat/messages/${forwarded.id}/forward-origin`);
    await s.page.locator(`.messages > .msg[data-msg-id="${forwarded.id}"]`).getByText(/Forwarded/).click(); await origin.wanted();
    await click(s, BUDI_NAME); await shown(s, budiDm, BUDI_NAME, 'picked after');
    await origin.release(); await stays(s, budiDm, BUDI_NAME, 'the late origin');
  });

  // ── Nothing that answers late, and nothing left over, lands on the next chat ──

  await run('Search in chat: the previous chat\'s results do not arrive in the next one', async () => {
    const s = await open(); await openChat(s);
    await click(s, GROUP); await shown(s, GRP, GROUP, 'start'); await dismissTour(s, 300);
    // The SQLite test host cannot run the search (Postgres ILike), so the group's answer is given here: a real message of that chat.
    const hit = (await history(GRP)).find(m => m.content === 'Line 2 report is ready.');
    const results = hold(s, `/api/chat/rooms/${GRP}/search`, { reply: { items: [hit], totalCount: 1, page: 1, pageSize: 20 } });
    await s.page.locator('.conv-header button[aria-label="Search in chat"]').first().click();
    await s.page.locator('input[placeholder="Search messages..."]').pressSequentially('report', { delay: 20 }); await results.wanted();
    await click(s, RATNA_NAME); await shown(s, DM, RATNA_NAME, 'the next chat');
    await results.release();
    assert.equal(await s.page.locator('.search-results:has-text("Line 2 report is ready")').count(), 0, "the other chat's results");
  });

  await run('A confirm dialog opened for one chat is gone in the next (it would act on the wrong one)', async () => {
    const s = await open(); await openChat(s);
    await click(s, GROUP); await shown(s, GRP, GROUP, 'start'); await dismissTour(s, 300);
    await openInfo(s, GROUP);
    await s.page.locator('.inset-action-row.danger', { hasText: 'Leave' }).first().click();
    const dialog = s.page.getByText(`Leave ${GROUP}?`);
    await dialog.first().waitFor();
    await link(s, `/chat/${DM}`); await eventually(() => header(s, RATNA_NAME).isVisible(), 'the linked chat');
    await s.page.waitForTimeout(500);
    assert.equal(await dialog.count(), 0, 'the leave dialog of the other chat is still up');
  });

  await run('The previous chat\'s pinned bar never shows while the next chat\'s pins load', async () => {
    const message = (await history(GRP)).find(m => m.content === 'Line 2 report is ready.');
    await api('POST', `/api/chat/rooms/${GRP}/pins/${message.id}`);
    try {
      const s = await open(); await openChat(s);
      await click(s, GROUP); await shown(s, GRP, GROUP, 'start');
      await s.page.locator('.sticky-pinned-bar').waitFor();
      const pins = hold(s, `/api/chat/rooms/${DM}/pins`);
      await click(s, RATNA_NAME); await pins.wanted(); await shown(s, DM, RATNA_NAME, 'the next chat');
      assert.equal(await s.page.locator('.sticky-pinned-bar').count(), 0, "the other chat's pin");
      await pins.release();
    } finally { await api('DELETE', `/api/chat/rooms/${GRP}/pins/${message.id}`); }
  });

  await run('Profile cards answered in reverse order show the person picked last', async () => {
    const budiSays = await send(crew, 'from budi', BUDI), ratnaSays = await send(crew, 'from ratna', RATNA);
    const s = await open(); await openChat(s);
    await click(s, OTHER); await shown(s, crew, OTHER, 'start'); await dismissTour(s, 300);
    const budi = hold(s, `/api/chat/users/${BUDI.id}`);
    const avatar = m => s.page.locator(`.messages > .msg[data-msg-id="${m.id}"] button.msg-avatar`).click();
    await avatar(budiSays); await budi.wanted();
    await s.page.mouse.click(300, 500);                                  // closes the panel, as a click outside it does
    await s.page.locator('.chat-detail-panel.on').waitFor({ state: 'detached' });
    await avatar(ratnaSays);
    const panel = s.page.locator('.chat-detail-panel.on');
    await eventually(async () => (await panel.innerText()).includes(RATNA.email), 'Ratna\'s card');
    await budi.release();
    assert.ok((await panel.innerText()).includes(RATNA.email), 'the late profile replaced the one on screen');
  });

  await run('Phone: the contact info of the next person never shows the previous one\'s department', async () => {
    const s = await open({ phone: true });
    s.stubs[`/api/chat/users/${RATNA.id}`] = { nik: '', name: RATNA_NAME, department: 'Ratna Only Dept', email: RATNA.email, status: 'online', userId: RATNA.id };
    await openChat(s);
    await tap(s, RATNA_NAME); await shown(s, DM, RATNA_NAME, 'start'); await dismissTour(s, 300);
    await s.page.locator('.conv-header .m-back').tap(); await eventually(() => path(s) === '/chat', 'back');
    hold(s, `/api/chat/users/${BUDI.id}`);
    await tap(s, BUDI_NAME); await shown(s, budiDm, BUDI_NAME, 'the next chat');
    await header(s, BUDI_NAME).tap();
    const sub = s.page.locator('.m-chat-info small').first();
    await sub.waitFor();
    assert.doesNotMatch(await sub.innerText(), /Ratna Only Dept/);
  });

  await run('Events of the previous chat do not arrive in the next one\'s panel', async () => {
    const s = await open(); await openChat(s);
    await click(s, GROUP); await shown(s, GRP, GROUP, 'start'); await dismissTour(s, 300);
    const events = hold(s, `/api/meetings/room/${GRP}`, { reply: [{ id: crypto.randomUUID(), title: 'Old Room Meeting', startAt: new Date(Date.now() + 864e5).toISOString(), endAt: new Date(Date.now() + 90e6).toISOString(), type: 'meeting' }] });
    await openInfo(s, GROUP);
    await s.page.locator('.inset-sec-header:has-text("Events") .inset-see-all').click(); await events.wanted();
    await link(s, `/chat/${crew}`); await shown(s, crew, OTHER, 'the next chat');
    await events.release();
    if (!await s.page.locator('.chat-detail-panel.on').count()) await openInfo(s, OTHER);
    await s.page.waitForTimeout(800);
    assert.equal(await s.page.getByText('Old Room Meeting').count(), 0, "the other chat's meeting");
  });

  await run('A thread that loads after its chat was left is not marked read', async () => {
    await api('POST', `/api/chat/messages/${seed.threadParentId}/thread`, { content: `@[Demo User](u:${ME.id}) see this`, idempotencyKey: crypto.randomUUID(), roomId: GRP }, RATNA);
    const s = await open(); await openChat(s);
    await click(s, GROUP); await shown(s, GRP, GROUP, 'start'); await dismissTour(s, 300);
    const thread = hold(s, `/api/chat/messages/${seed.threadParentId}/thread`);
    await s.page.locator(`.messages > .msg[data-msg-id="${seed.threadParentId}"] .thread-link`).click(); await thread.wanted();
    await click(s, RATNA_NAME); await shown(s, DM, RATNA_NAME, 'the next chat');
    await thread.release();
    assert.ok(!s.asked.some(a => a.startsWith(`POST /api/chat/messages/${seed.threadParentId}/thread/read`)), 'the left thread was marked read');
  });

  await run('A group archived from settings, answered late, does not close the chat opened meanwhile', async () => {
    const spare = (await api('POST', '/api/chat/rooms/group', { name: SPARE, memberIds: [RATNA.id, BUDI.id] })).id;
    await send(spare, 'spare hello');
    const s = await open(); await openChat(s);
    await click(s, SPARE); await shown(s, spare, SPARE, 'start'); await dismissTour(s, 300);
    const archive = hold(s, `/api/chat/rooms/${spare}/archive`, { method: 'POST' });
    await openInfo(s, SPARE);
    await s.page.locator('.chat-detail-panel .inset-action-row', { hasText: /settings/i }).first().click();
    await s.page.locator('.chat-detail-panel').getByRole('button', { name: /archive/i }).last().click();
    await confirmIt(s); await archive.wanted();
    await link(s, `/chat/${DM}`); await shown(s, DM, RATNA_NAME, 'the next chat');
    await archive.release(); await stays(s, DM, RATNA_NAME, 'the late archive');
  });

  await run('Searching for a message in one chat stops when another chat is picked', async () => {
    const s = await open(); await openChat(s);
    const claimsOlder = async id => ({ ...await api('GET', `/api/chat/rooms/${id}/messages?pageSize=50`), totalCount: 999 });
    s.stubs[`/api/chat/rooms/${budiDm}/messages`] = await claimsOlder(budiDm);
    s.stubs[`/api/chat/rooms/${DM}/messages`] = await claimsOlder(DM);
    const older = hold(s, `/api/chat/rooms/${DM}/messages`, { when: u => u.searchParams.has('before'), reply: { items: [], totalCount: 0, page: 1, pageSize: 50 } });
    await link(s, `/chat/${DM}?jump=${crypto.randomUUID()}`); await older.wanted();
    await click(s, BUDI_NAME); await eventually(() => header(s, BUDI_NAME).isVisible(), 'the next chat');
    await older.release();
    assert.equal(s.asked.filter(a => a.includes(`/rooms/${budiDm}/messages?before=`)).length, 0, 'the other chat was searched for it');
  });

  await run('A block answered late marks the person it was for, not the one on screen', async () => {
    const s = await open(); await openChat(s);
    await click(s, RATNA_NAME); await shown(s, DM, RATNA_NAME, 'start'); await dismissTour(s, 300);
    const block = hold(s, `/api/chat/users/${RATNA.id}/block`, { method: 'POST', reply: {} });   // never reaches the server
    await openInfo(s, RATNA_NAME);
    await s.page.locator('.inset-action-row', { hasText: 'Block contact' }).click();
    await confirmIt(s); await block.wanted();
    await click(s, BUDI_NAME); await shown(s, budiDm, BUDI_NAME, 'the next chat');
    await block.release();
    if (!await s.page.locator('.inset-action-row', { hasText: /lock contact/ }).count()) await openInfo(s, BUDI_NAME);
    assert.equal(await s.page.locator('.inset-action-row', { hasText: 'Unblock contact' }).count(), 0, 'Budi shows as blocked');
  });

  // ── Messages go where they were sent from ──

  await run('A voice message still uploading is sent to the chat it was recorded in', async () => {
    const s = await open(); await openChat(s);
    await click(s, RATNA_NAME); await shown(s, DM, RATNA_NAME, 'start'); await dismissTour(s, 300);
    const voices = async id => (await history(id)).filter(m => m.content === '(voice)').length;
    const [inDm, inGroup] = [await voices(DM), await voices(GRP)];
    const upload = hold(s, '/api/chat/attachments/upload', { method: 'POST' });
    await s.page.locator('button[aria-label="Record voice message"]').click();
    await s.page.locator('button[aria-label="Send voice message"]').waitFor(); await s.page.waitForTimeout(1500);
    await s.page.locator('button[aria-label="Send voice message"]').click(); await upload.wanted();
    await click(s, GROUP); await shown(s, GRP, GROUP, 'the next chat');
    await upload.release();
    await eventually(async () => await voices(DM) === inDm + 1, 'it never reached the chat it was recorded in');
    assert.equal(await voices(GRP), inGroup, 'it was sent to the chat picked afterwards');
  });

  await run('A recording not sent is dropped when another chat is picked, not carried into it', async () => {
    const s = await open(); await openChat(s);
    await click(s, RATNA_NAME); await shown(s, DM, RATNA_NAME, 'start'); await dismissTour(s, 300);
    await s.page.locator('button[aria-label="Record voice message"]').click();
    await s.page.locator('button[aria-label="Send voice message"]').waitFor();
    await click(s, GROUP); await eventually(() => header(s, GROUP).isVisible(), 'the next chat'); await s.page.waitForTimeout(1500);
    assert.equal(await s.page.locator('button[aria-label="Send voice message"]').count(), 0, 'still recording in the next chat');
  });

  // ── Review nits ──

  await run('"Keep editing" drops the jump that was waiting for the other chat', async () => {
    const message = (await history(GRP)).find(m => m.content === 'Line 2 report is ready.');
    await api('POST', `/api/chat/saved/${message.id}`);
    try {
      const s = await open(); await openChat(s);
      await click(s, BUDI_NAME); await shown(s, budiDm, BUDI_NAME, 'start'); await dismissTour(s, 300);
      const mine = 'mine-' + Math.random().toString(36).slice(2, 7);
      await box(s).click(); await s.page.keyboard.type(mine); await s.page.keyboard.press('Enter');
      await s.page.locator('.messages > .msg', { hasText: mine }).locator('.bmeta:not(.ghost) .msg-status:not(.pending)').waitFor();
      await s.page.keyboard.press('ArrowUp'); await s.page.locator('.edit-bar').waitFor(); await s.page.keyboard.type(' x');
      await s.page.locator('.room-more-menu-btn').click(); await s.page.locator('.room-more-pop button', { hasText: 'Saved messages' }).click();
      await s.page.locator('.cgd-card', { hasText: 'Line 2 report' }).first().click();
      await s.page.locator('.ask-card button', { hasText: 'Keep editing' }).click();
      await s.page.locator('.edit-bar .close-reply').click(); await s.page.locator('.ask-card button', { hasText: 'Discard' }).click();
      await click(s, GROUP);
      const jumped = await s.page.waitForSelector(`.msg[data-msg-id="${message.id}"].highlighted`, { timeout: 4000 }).then(() => true, () => false);
      assert.ok(!jumped, 'the abandoned jump ran when the chat was opened later');
    } finally { await api('DELETE', `/api/chat/saved/${message.id}`); }
  });

  await run('A chat that fails to load keeps its bell notification until a retry shows it', async () => {
    const s = await open(); await openChat(s);
    const reads = () => s.asked.filter(a => a.startsWith('POST /api/notifications/v1/read-by-target')).length;
    s.stubs['/api/notifications/v1/inbox'] = { items: [], unreadCount: 2, total: 0, page: 1, pageSize: 6 };
    await openChat(s); await s.page.waitForTimeout(1000);
    const broken = hold(s, `/api/chat/rooms/${crew}/messages`, { reply: { code: 'error' }, status: 500 });
    await click(s, OTHER); await broken.wanted(); await broken.release();
    assert.equal(reads(), 0, 'marked read although the chat did not load');
    await s.page.getByRole('button', { name: /try again|retry/i }).first().click();
    await eventually(() => reads() === 1, 'not marked read after the retry showed it');
  });

  await browser.close();
  if (errors.length) console.log('page errors:\n  ' + errors.join('\n  '));
  console.log(failed.length ? `${failed.length} failed` : 'all passed');
  process.exit(failed.length || errors.length ? 1 : 0);
})();
