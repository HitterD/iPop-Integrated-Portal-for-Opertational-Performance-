// Profile photos on the first bubble of a run when /chat/{id} is opened cold (BIGIS 189), in real Chromium: the Blazor app is served by
// IPop.WebHost, the API is mocked in the browser, nothing real is touched. The photo map (/api/photos) is loaded by the shell in
// parallel with the chat page, so on a deep link it can land AFTER the first bubbles were drawn. The bubbles must then redraw with the
// photo instead of keeping the initials until some unrelated event re-renders the page.
// Serve first: dotnet run --project src/IPop.WebHost --urls http://127.0.0.1:5173   Run: BASE=http://127.0.0.1:5173 node tests/chat-coldlink-avatar.browser.cjs
// CHROME=<path> uses an installed Chromium. OUT=<dir> saves screenshots.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');

const BASE = process.env.BASE || 'http://127.0.0.1:5173';
const OUT = process.env.OUT;
if (OUT) fs.mkdirSync(OUT, { recursive: true });

const g = (n) => `00000000-0000-0000-0000-${String(n).padStart(12, '0')}`;
const ROOM = g(900), PHOTO_ID = g(777);
const ME = { nik: '0001', name: 'Demo User', position: 'Engineer', department: 'ICT', departmentCode: 'ICT', site: 'HQ', siteCode: 'HQ',
  manager: null, email: 'demo@example.test', extension: null, location: null, status: 'online', roles: ['Employee'] };
// The photo map is keyed by user id (item 237; Rina is member g(2)). Rina has a profile photo, Dimas does not: the photo shows on Rina's first bubble, Dimas keeps his initials.
const MEMBERS = [['0001', 'Demo User', 'member', 1], ['19-0001', 'Rina Kartika', 'member', 2], ['19-0002', 'Dimas Prasetyo', 'member', 3]]
  .map(([nik, name, role, n]) => ({ userId: g(n), nik, name, role, presenceStatus: 'off', lastSeenAt: null }));
const at = (min) => new Date(Date.UTC(2026, 11, 17, 3, min)).toISOString();
const msg = (n, nik, name, min, text) => ({ id: g(500 + n), roomId: ROOM, senderId: MEMBERS.find(m => m.nik === nik).userId, senderName: name, senderNik: nik, type: 'text', content: text,
  createdAt: at(min), editedAt: null, isDeleted: false, deletedByType: null, replyToId: null, replyPreview: null, threadParentId: null, threadReplyCount: 0, lastThreadReplyAt: null,
  attachments: [], reactions: [], mentionedNiks: [], mentionsAll: false, idempotencyKey: g(900 + n), deliveryStatus: null });
const MESSAGES = [msg(1, '19-0001', 'Rina Kartika', 0, 'Line 2 report is ready.'), msg(2, '19-0001', 'Rina Kartika', 1, 'Uploading the photos now.'),
  msg(3, '19-0002', 'Dimas Prasetyo', 5, 'Thanks, forwarding it.'), msg(4, '19-0002', 'Dimas Prasetyo', 6, 'Is the conveyor back up?')];
const ROOM_ITEM = { id: ROOM, type: 'group', name: 'Line 2 Daily', recipientNik: null, recipientName: null, lastMessage: MESSAGES[3].content, lastMessageAt: MESSAGES[3].createdAt,
  unreadCount: 0, isMuted: false, isArchived: false, isPinned: false, presenceStatus: null, hasDraft: false, hasUnreadMention: false, muteExpiresAt: null, readReceiptsEnabled: true };
const ROOM_DETAIL = { id: ROOM, type: 'group', name: 'Line 2 Daily', description: null, memberCount: 3, onlineCount: 0, members: MEMBERS, currentUserRole: 'member',
  mentionDirectory: [], readReceiptsEnabled: true, avatarColor: null, avatarUrl: null, allowMemberMentionAll: true };
// A valid 4x4 PNG so the background-image really loads.
const PNG = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAYAAACp8Z5+AAAAFklEQVR4nGP8z8Dwn4EIwESMolGFyAoBEOQBCX2PVp0AAAAASUVORK5CYII=', 'base64');

/** `photos`: 'first' = the messages are held until the photo map has answered (the photos are known before any bubble is drawn);
 *  'after-bubbles' = the photo map is held until the first bubbles are on screen (the deep-link race, worst case).
 *  Left alone, a cold load asks /api/photos only after the room and its messages, so it loses the race by itself. */
async function newPage(browser, { photos }) {
  const ctx = await browser.newContext({ viewport: { width: 1440, height: 900 } });
  await ctx.addInitScript(() => { try { localStorage.setItem('ipop-theme', 'light'); localStorage.setItem('ipop.refresh', 'r'); } catch {} });
  const page = await ctx.newPage();
  const errors = [], unmocked = [];
  let release, photosDone; const held = new Promise(r => release = r), photosAnswered = new Promise(r => photosDone = r);
  page.on('pageerror', e => errors.push(e.message));
  if (process.env.DEBUG_REQ) { page.on('request', r => { const u = new URL(r.url()); if (/^\/(api|hubs)/.test(u.pathname)) console.log('  req', r.method(), u.pathname); }); page.on('console', m => m.type() === 'error' && console.log('  console', m.text().slice(0, 160))); }
  await page.route('**/api/**', async r => {
    const p = new URL(r.request().url()).pathname;
    const json = body => r.fulfill({ contentType: 'application/json', body: JSON.stringify(body) });
    if (p === '/api/auth/refresh') return json({ accessToken: 'x.y.z', refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: false });
    if (p === '/api/directory/me') return json(ME);
    if (p === '/api/me/permissions') return json(['hub.use']);
    if (p === '/api/photos') { if (photos === 'after-bubbles') await held; await json({ [g(2)]: PHOTO_ID }); return photosDone(); }
    if (p.startsWith('/api/photos/')) return r.fulfill({ contentType: 'image/png', body: PNG });
    if (p === '/api/chat/rooms') return json({ items: [ROOM_ITEM], totalCount: 1, page: 1, pageSize: 50 });
    if (p === '/api/chat/rooms/archived' || p === '/api/chat/rooms/search') return json({ items: [], totalCount: 0, page: 1, pageSize: 50 });
    if (p === `/api/chat/rooms/${ROOM}`) return json(ROOM_DETAIL);
    if (p === `/api/chat/rooms/${ROOM}/messages`) { if (photos === 'first') await photosAnswered; return json({ items: MESSAGES, totalCount: MESSAGES.length, page: 1, pageSize: 50 }); }
    if (p === `/api/chat/rooms/${ROOM}/pins`) return json([]);
    if (/^\/api\/(notifications|badges|presence|calls)/.test(p) || p.startsWith('/api/chat/')) return json(p.endsWith('/unread') || p.includes('badge') ? { count: 0 } : []);
    unmocked.push(p);
    return r.fulfill({ status: 404, contentType: 'application/json', body: '{}' });
  });
  return { ctx, page, errors, unmocked, release };
}

/** Every first bubble of a run: does its avatar have the photo as background image (a loaded url(...)) or only the palette colour? */
const avatars = (page) => page.$$eval('.msg-avatar', els => els.map(e => ({ initials: e.textContent.trim(), bg: getComputedStyle(e).backgroundImage })));
const hasPhoto = (a) => /url\(.*\/api\/photos\/.+\)/.test(a.bg);
const bubblesDrawn = (page) => page.waitForFunction(() => document.querySelectorAll('.msg-avatar').length >= 2, null, { timeout: 60000 });

async function coldLink(browser, photos) {
  const t = await newPage(browser, { photos });
  await t.page.goto(`${BASE}/chat/${ROOM}`);
  await bubblesDrawn(t.page);
  if (photos === 'after-bubbles') { await t.page.waitForTimeout(500); t.release(); }
  return t;
}

const results = [];
const run = async (name, fn) => { try { await fn(); console.log('ok  ', name); } catch (e) { results.push(name); console.log('FAIL', name, '\n    ', e.message.split('\n')[0]); } };

(async () => {
  const browser = await chromium.launch(process.env.CHROME ? { executablePath: process.env.CHROME } : {});
  try {
    await run('cold link, photo map lands after the first bubbles: the person with a photo gets it, the one without keeps initials', async () => {
      const { ctx, page, errors, unmocked } = await coldLink(browser, 'after-bubbles');
      await page.waitForFunction(() => [...document.querySelectorAll('.msg-avatar')].some(e => /url\(/.test(getComputedStyle(e).backgroundImage)), null, { timeout: 8000 }).catch(() => {});
      const a = await avatars(page);
      if (OUT) await page.screenshot({ path: `${OUT}/cold-after-bubbles.png` });
      assert.equal(a.length, 2, `two runs, two avatars: ${JSON.stringify(a)}`);
      assert.ok(hasPhoto(a[0]), `Rina's avatar shows her photo: ${JSON.stringify(a[0])}`);
      assert.ok(!hasPhoto(a[1]), `Dimas has no photo: ${JSON.stringify(a[1])}`);
      assert.equal(a[1].initials.replace(/\s+/g, '').slice(0, 2), 'DP', 'Dimas keeps his initials');
      assert.deepEqual(errors, []); assert.ok(!unmocked.some(p => p.includes('photos')), `unmocked: ${unmocked}`);
      await ctx.close();
    });

    await run('cold link, photo map is already there: the same result', async () => {
      const { ctx, page } = await coldLink(browser, 'first');
      await page.waitForFunction(() => [...document.querySelectorAll('.msg-avatar')].some(e => /url\(/.test(getComputedStyle(e).backgroundImage)), null, { timeout: 8000 }).catch(() => {});
      const a = await avatars(page);
      assert.equal(a.length, 2);
      assert.ok(hasPhoto(a[0]), `Rina's avatar shows her photo: ${JSON.stringify(a[0])}`);
      assert.ok(!hasPhoto(a[1]), `Dimas has no photo: ${JSON.stringify(a[1])}`);
      await ctx.close();
    });

    await run('normal navigation (dashboard first, then the room from the list): photo and initials as expected', async () => {
      const t = await newPage(browser, { photos: 'first' });
      const photosIn = t.page.waitForResponse(r => new URL(r.url()).pathname === '/api/photos', { timeout: 90000 });
      await t.page.goto(`${BASE}/dashboard`);
      await photosIn;
      await t.page.waitForTimeout(1000);
      await t.page.evaluate(id => window.Blazor.navigateTo(`/chat/${id}`), ROOM);   // in-app navigation, no reload: the photo map is already there
      await bubblesDrawn(t.page);
      await t.page.waitForTimeout(500);
      const a = await avatars(t.page);
      assert.equal(a.length, 2);
      assert.ok(hasPhoto(a[0]), `Rina's avatar shows her photo: ${JSON.stringify(a[0])}`);
      assert.ok(!hasPhoto(a[1]), `Dimas has no photo: ${JSON.stringify(a[1])}`);
      await t.ctx.close();
    });
  } finally { await browser.close(); }
  if (results.length) { console.log(`\n${results.length} failed`); process.exit(1); }
  console.log('\nall passed');
})();
