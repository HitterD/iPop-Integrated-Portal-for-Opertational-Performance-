// An ordinary user never receives a NIK from /api/chat/users/* (office rule), and the chat screens that use it still work:
// real Chromium, real mouse and keyboard, the Blazor app served by IPop.WebHost. The /api/chat/users/directory and /api/chat/users/{key}
// answers are the REAL endpoints (tests/IPop.SearchApiHost, seeded SQLite, signed in as the ordinary user ME-1); everything else is
// stubbed in the browser, nothing real is touched. /users/search uses Npgsql-only ILike, so the browser answers it with the same shape
// ChatUserEndpoints.ShapeSearch produces (that function is unit-tested), built from the real directory rows.
// Checks, as a non-admin: New chat (photo + tint come from the server, the DM is opened by user id), New group (chips), the Add member
// popup in the group drawer, a mailto: link in Mail (recipient resolved by user id) and the profile drawer.
// Start first: dotnet run --project tests/IPop.SearchApiHost -- http://127.0.0.1:5290 ; dotnet run --project src/IPop.WebHost --urls http://127.0.0.1:5173
// Run: BASE=http://127.0.0.1:5173 SEARCH_API=http://127.0.0.1:5290 node tests/chat-users-no-nik.browser.cjs   (CHROME=<path>, OUT=<dir> are optional)
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');

const BASE = process.env.BASE || 'http://127.0.0.1:5173';
const SEARCH_API = process.env.SEARCH_API;
if (!SEARCH_API) { console.error('SEARCH_API is not set (start tests/IPop.SearchApiHost and pass its URL)'); process.exit(2); }
const OUT = process.env.OUT;
if (OUT) fs.mkdirSync(OUT, { recursive: true });

const PHOTO_ID = '0f1e2d3c-4b5a-4968-8776-655443322110';   // seeded for Indah Permatasari (19-0999)
const { NIK_SHAPE } = require('./nik-shape.cjs');           // every NIK the seed knows, as a standalone token (a GUID piece like "19-0972" is not one)
const ME = { nik: '0001', name: 'Demo User', position: null, department: 'ICT', departmentCode: 'ICT', site: 'HQ', siteCode: 'HQ',
  manager: null, email: 'demo@example.test', extension: null, location: null, status: 'online', roles: ['Employee'], userId: '99999999-9999-4999-8999-999999999999' };
// A valid 4x4 PNG so the photo background really loads.
const PNG = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAYAAACp8Z5+AAAAFklEQVR4nGP8z8Dwn4EIwESMolGFyAoBEOQBCX2PVp0AAAAASUVORK5CYII=', 'base64');
const hexToRgb = h => { const n = parseInt(h.slice(1), 16); return `rgb(${n >> 16}, ${(n >> 8) & 255}, ${n & 255})`; };
const g = n => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
const ROOM = g(900);

(async () => {
  const dir = await (await fetch(SEARCH_API + '/api/chat/users/directory')).json();   // the real rows, as the ordinary user sees them
  const by = name => dir.find(p => p.name === name);
  const indah = by('Indah Permatasari'), budi = by('Budi Santoso'), ratna = by('Ratna Wulandari');
  assert.ok(indah && budi && ratna, 'seed has Indah, Budi and Ratna');
  assert.equal(indah.photoId, PHOTO_ID);
  // The group room: the signed-in demo user owns it; the two members carry their real user ids and the NIKs a MemberDto still has today.
  const members = [{ userId: ME.userId, nik: ME.nik, name: ME.name, role: 'owner', presenceStatus: 'on', lastSeenAt: null },
    { userId: ratna.id, nik: '19-0100', name: ratna.name, role: 'member', presenceStatus: 'off', lastSeenAt: null },
    { userId: budi.id, nik: '19-0500', name: budi.name, role: 'member', presenceStatus: 'off', lastSeenAt: null }];
  const at = min => new Date(Date.UTC(2026, 11, 17, 3, min)).toISOString();
  const msg = (n, m, min, text) => ({ id: g(500 + n), roomId: ROOM, senderId: m.userId, senderName: m.name, senderNik: m.nik, type: 'text', content: text, createdAt: at(min), editedAt: null,
    isDeleted: false, deletedByType: null, replyToId: null, replyPreview: null, threadParentId: null, threadReplyCount: 0, lastThreadReplyAt: null, attachments: [], reactions: [],
    mentionedNiks: [], mentionsAll: false, idempotencyKey: g(900 + n), deliveryStatus: null });
  const MESSAGES = [msg(1, members[1], 0, 'Line 2 report is ready.'), msg(2, members[2], 5, 'Thanks, forwarding it.')];
  const ROOM_ITEM = { id: ROOM, type: 'group', name: 'Line 2 Daily', recipientNik: null, recipientName: null, lastMessage: MESSAGES[1].content, lastMessageAt: MESSAGES[1].createdAt, unreadCount: 0,
    isMuted: false, isArchived: false, isPinned: false, presenceStatus: null, hasDraft: false, hasUnreadMention: false, muteExpiresAt: null, readReceiptsEnabled: true };
  const ROOM_DETAIL = { id: ROOM, type: 'group', name: 'Line 2 Daily', description: null, memberCount: 3, onlineCount: 1, members, currentUserRole: 'owner', mentionDirectory: [],
    readReceiptsEnabled: true, avatarColor: null, avatarUrl: null, allowMemberMentionAll: true };

  const browser = await chromium.launch(process.env.CHROME ? { executablePath: process.env.CHROME } : {});
  const errors = [], unmocked = [];
  /** A fresh browser context per scenario (a draft left open by one must not leak into the next); `st` collects what the page sent and received. */
  const newPage = async () => {
  const ctx = await browser.newContext({ viewport: { width: 1440, height: 900 } });
  await ctx.addInitScript(() => { try { localStorage.setItem('ipop-theme', 'light'); localStorage.setItem('ipop.refresh', 'r'); } catch {} });
  const page = await ctx.newPage();
  const wire = [], posts = [];
  page.on('pageerror', e => errors.push(e.message));
  await page.route('**/api/**', async r => {
    const req = r.request(), u = new URL(req.url()), p = u.pathname, q = u.searchParams, method = req.method();
    const json = (body, status = 200) => r.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
    if (p === '/api/auth/refresh') return json({ accessToken: 'x.y.z', refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: false });
    if (p === '/api/directory/me') return json(ME);
    if (p === '/api/me/permissions') return json(['hub.use']);
    if (p === '/api/photos') return json({});
    if (p.startsWith('/api/photos/')) return r.fulfill({ contentType: 'image/png', body: PNG });
    // The REAL endpoints: what the browser gets is exactly what the API sends an ordinary user.
    if (p === '/api/chat/users/directory' || (/^\/api\/chat\/users\/[^/]+$/.test(p) && p !== '/api/chat/users/search')) {
      const resp = await r.fetch({ url: SEARCH_API + p + u.search });
      wire.push({ path: p, status: resp.status(), body: await resp.text() });
      return r.fulfill({ response: resp });
    }
    if (p === '/api/chat/users/search') {
      const term = (q.get('q') || '').toLowerCase();
      return json(dir.filter(x => x.name.toLowerCase().includes(term) || (x.email || '').toLowerCase().includes(term)).slice(0, 20)
        .map(x => ({ id: x.id, nik: null, name: x.name, email: x.email, photoId: x.photoId, avatarColor: x.avatarColor })));
    }
    if (p === '/api/chat/rooms') return json({ items: [ROOM_ITEM], totalCount: 1, page: 1, pageSize: 50 });
    if (p === '/api/chat/rooms/archived' || p === '/api/chat/rooms/search') return json({ items: [], totalCount: 0, page: 1, pageSize: 50 });
    if (p === `/api/chat/rooms/${ROOM}`) return json(ROOM_DETAIL);
    if (p === `/api/chat/rooms/${ROOM}/messages`) return json({ items: MESSAGES, totalCount: MESSAGES.length, page: 1, pageSize: 50 });
    if (method === 'POST' && p.startsWith('/api/mail')) { posts.push({ p, body: req.postDataJSON() }); return json({ id: g(1), sent: true }); }
    if (method === 'POST' && (p === '/api/chat/rooms/dm' || p === `/api/chat/rooms/${ROOM}/members`)) { posts.push({ p, body: req.postDataJSON() }); return json({}, p.endsWith('/dm') ? 400 : 200); }
    if (p.startsWith('/api/mail/folders/')) return json({ items: [], totalCount: 0, page: 1, pageSize: 50, nextCursor: null });
    if (p === '/api/mail/counts') return json({ inboxUnread: 0, inboxTotal: 0, sentTotal: 0, draftTotal: 0, starredTotal: 0, archiveTotal: 0, trashTotal: 0, scheduledTotal: 0, inboxStarred: 0 });
    if (/^\/api\/(notifications|badges|presence|calls|mail|calendar|directory)/.test(p) || p.startsWith('/api/chat/')) return json(p.endsWith('/unread') || p.includes('badge') ? { count: 0 } : []);
    unmocked.push(p);
    return r.fulfill({ status: 404, contentType: 'application/json', body: '{}' });
  });
  return { ctx, page, wire, posts };
  };
  const shot = (page, name) => OUT ? page.screenshot({ path: `${OUT}/${name}.png` }) : null;
  const bg = (page, sel, within) => page.locator(within ? `${within} ${sel}` : sel).first().evaluate(e => ({ image: getComputedStyle(e).backgroundImage, color: getComputedStyle(e).backgroundColor }));
  const results = [];
  const run = async (name, fn) => {
    const t = await newPage();
    try { await fn(t.page, t); console.log('ok  ', name); }
    catch (e) { results.push(name); await shot(t.page, 'FAIL-' + results.length); console.log('FAIL', name, '\n    ', e.message.split('\n').slice(0, 4).join('\n     ')); }
    await t.ctx.close();
  };
  const openChat = async (page, path = '/chat') => { await page.goto(`${BASE}${path}`); await page.waitForSelector(path === '/chat' ? '.compose-btn' : '.msg-avatar', { timeout: 90000 }); };

  await run('New chat: the directory has no NIK on the wire; the photo and the tint come from the server', async (page, { wire }) => {
    await openChat(page);
    await page.click('.compose-btn');
    await page.waitForFunction(() => document.querySelectorAll('.nc-list .nc-row:not(.nc-new-group)').length >= 30, null, { timeout: 30000 });
    const w = wire.find(x => x.path === '/api/chat/users/directory');
    assert.ok(w && w.status === 200, 'directory answered');
    assert.ok(!NIK_SHAPE.test(w.body), `no NIK anywhere in the directory payload: ${(w.body.match(NIK_SHAPE) || [])[0]}`);
    assert.ok(JSON.parse(w.body).every(x => x.nik === null && !('position' in x)), 'nik is null and no position is sent');
    const photo = await bg(page, '.pav', '.nc-row:has-text("Indah Permatasari")');
    assert.match(photo.image, new RegExp(`/api/photos/${PHOTO_ID}`), `Indah's photo shows: ${JSON.stringify(photo)}`);
    const plain = await bg(page, '.pav', '.nc-row:has-text("Budi Santoso")');
    assert.equal(plain.image, 'none', 'Budi has no photo');
    assert.equal(plain.color, hexToRgb(budi.avatarColor), `Budi's tint is the one the server sent (${budi.avatarColor}): ${plain.color}`);
    await shot(page, 'new-chat');
  });

  await run('New chat: a click opens the DM by user id', async (page, { posts }) => {
    await openChat(page);
    await page.click('.compose-btn');
    await page.waitForSelector('.nc-row:has-text("Budi Santoso")', { timeout: 30000 });
    await page.click('.nc-row:has-text("Budi Santoso")');
    await page.waitForFunction(() => true);
    await new Promise(r => setTimeout(r, 800));
    assert.deepEqual(posts.filter(x => x.p === '/api/chat/rooms/dm').map(x => x.body), [{ recipientId: budi.id }], 'the DM request carries the user id');
  });

  await run('New group: picked members show their photo and tint as chips', async (page) => {
    await openChat(page);
    await page.click('.room-more-menu-btn');
    await page.click('[role=menuitem]:has-text("New group")');
    await page.waitForSelector('.nc-row:has-text("Indah Permatasari")', { timeout: 30000 });
    await page.click('.nc-row:has-text("Indah Permatasari")');
    await page.click('.nc-row:has-text("Budi Santoso")');
    const chip = await bg(page, '.pav', '.nc-chip:has-text("Indah")');
    assert.match(chip.image, new RegExp(`/api/photos/${PHOTO_ID}`), `Indah's chip shows her photo: ${JSON.stringify(chip)}`);
    const chip2 = await bg(page, '.pav', '.nc-chip:has-text("Budi")');
    assert.equal(chip2.color, hexToRgb(budi.avatarColor), "Budi's chip keeps the server tint");
    await shot(page, 'new-group');
  });

  await run('Add member popup in the group drawer: results keep photo and tint; picking one posts the user id', async (page, { posts }) => {
    await openChat(page, `/chat/${ROOM}`);
    await page.click('.header-info');   // the group drawer
    await page.click('[aria-label="Add members"]', { timeout: 30000 });
    await page.waitForSelector('.add-member-popup input', { timeout: 10000 });
    await page.fill('.add-member-popup input', 'indah');
    await page.waitForSelector('.add-user-item:has-text("Indah Permatasari")', { timeout: 10000 });
    const a = await bg(page, '.pav', '.add-user-item:has-text("Indah Permatasari")');
    assert.match(a.image, new RegExp(`/api/photos/${PHOTO_ID}`), `Indah's result shows her photo: ${JSON.stringify(a)}`);
    await shot(page, 'add-member');
    await page.fill('.add-member-popup input', 'budi');
    await page.waitForSelector('.add-user-item:has-text("Budi Santoso")', { timeout: 10000 });
    const b = await bg(page, '.pav', '.add-user-item:has-text("Budi Santoso")');
    assert.equal(b.color, hexToRgb(budi.avatarColor), `Budi's result keeps the server tint: ${b.color}`);
    await page.fill('.add-member-popup input', 'indah');
    await page.click('.add-user-item:has-text("Indah Permatasari")');
    await new Promise(r => setTimeout(r, 800));
    assert.deepEqual(posts.map(x => [x.p, x.body]), [[`/api/chat/rooms/${ROOM}/members`, { userId: indah.id }]], 'the member is added by user id');
  });

  await run('Profile drawer: opened by the user id of the message sender (item 237), the answer has no NIK, the drawer shows the person', async (page, { wire }) => {
    await openChat(page, `/chat/${ROOM}`);
    const answered = page.waitForResponse(r => new URL(r.url()).pathname === `/api/chat/users/${ratna.id}`, { timeout: 20000 });
    await page.click('.msg-avatar >> nth=0');
    await answered;
    await page.waitForSelector('.panel-title:has-text("Contact info"), :text("Contact info")', { timeout: 20000 });
    await page.waitForSelector('text=Add to Favorites', { timeout: 20000 });
    const w = wire.find(x => x.path === `/api/chat/users/${ratna.id}`);
    assert.ok(w && w.status === 200, `the profile was fetched: ${JSON.stringify(wire.map(x => x.path))}`);
    assert.ok(!NIK_SHAPE.test(w.body), 'the profile payload has no NIK');
    const j = JSON.parse(w.body);
    assert.equal(j.nik, ''); assert.equal(j.position, null); assert.equal(j.managerNik, null); assert.equal(j.userId, ratna.id);
    assert.equal(await page.locator('text=19-0100').count(), 0, 'the NIK is nowhere on the screen');
    await shot(page, 'profile');
  });

  await run('mailto: link in Mail: the recipient is found by e-mail and carried by user id, no "not an iPop user" warning', async (page, { posts }) => {
    await page.goto(`${BASE}/mail?toEmail=${encodeURIComponent(indah.email)}`);
    await page.waitForSelector('.chip:has-text("Indah Permatasari")', { timeout: 90000 });
    assert.equal(await page.locator(`text=isn't an iPop user`).count(), 0, 'no warning toast');
    // Send it: the recipient travels as the user id (the mail server resolves it, #96).
    await page.fill('input[placeholder="Subject"], .mc-subject input, input[aria-label="Subject"]', 'Hello');
    await page.click('button:has-text("Send") >> nth=0');
    await page.waitForFunction(() => true);
    for (let i = 0; i < 30 && !posts.some(x => x.p === '/api/mail/send'); i++) await new Promise(r => setTimeout(r, 200));
    assert.deepEqual(posts.filter(x => x.p === '/api/mail/send').map(x => x.body.to), [[indah.id]], 'the mail goes to the user id');
    await shot(page, 'mailto');
  });

  assert.deepEqual(errors, [], 'no page errors');
  assert.deepEqual(unmocked.filter(p => /chat\/users/.test(p)), [], 'no unmocked chat/users call');
  await browser.close();
  if (results.length) { console.log('\nFAILED:', results.join(' | ')); process.exit(1); }
  console.log('\nall passed');
})().catch(e => { console.error(e); process.exit(1); });
