// Hub avatars by user id, in real Chromium (item 229 step C): the Blazor app is served by IPop.WebHost, the API is mocked in the browser,
// nothing real is touched. Every Hub avatar must come from the user id (photo via /api/photos?by=id, colour from the id), the old
// NIK-keyed /api/photos map must never be requested, "Share to Chat" must draw direct chats by the user id from
// /api/hub/people/dm-recipients, and no NIK may appear in any request or on the page.
// Serve first: dotnet run --project src/IPop.WebHost --urls http://127.0.0.1:5173   Run: BASE=http://127.0.0.1:5173 node tests/hub-avatars.browser.cjs
// CHROME=<path> uses an installed Chromium. OUT=<dir> saves screenshots.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');

const BASE = process.env.BASE || 'http://127.0.0.1:5173';
const OUT = process.env.OUT;
if (OUT) fs.mkdirSync(OUT, { recursive: true });

const g = (n) => `00000000-0000-0000-0000-${String(n).padStart(12, '0')}`;
const SECRET = 'NIKSECRET'; // every NIK in this test starts with it: it must never reach the screen or a request
const PHOTO_ID = g(777);
const ME = { id: g(1), nik: `${SECRET}-0001`, name: 'Demo User' };
const RINA = { id: g(2), name: 'Rina Kartika', department: 'Marketing', photoUrl: null };
const DEDI = { id: g(3), name: 'Dedi Prasetyo', department: 'PPIC', photoUrl: null };
const ROOM_DM = g(900), ROOM_GROUP = g(901);
const TOPIC = g(500);
const me = { nik: ME.nik, name: ME.name, position: null, department: 'ICT', departmentCode: 'ICT', site: 'HQ', siteCode: 'HQ', manager: null,
  email: 'demo@example.test', extension: null, location: null, status: 'online', roles: ['Employee'], userId: ME.id };
const person = (p) => ({ id: p.id, name: p.name, department: p.department, photoUrl: p.photoUrl });
const MEP = person({ id: ME.id, name: ME.name, department: 'ICT', photoUrl: null });
const now = Date.now();
const iso = (min) => new Date(now - min * 60e3).toISOString();
const post = (n, author, body, min) => ({ id: g(600 + n), parentId: null, author: person(author), body, kind: 'reply', createdAt: iso(min), isNew: false, files: [],
  askTo: null, askToName: null, askAnswered: false, deleted: false, notedBy: [], notedByMe: false, pinned: false, reactions: [] });
const TOPIC_DTO = { id: TOPIC, kind: 'change', title: 'Mocca 25g stops after June 2027', need: 'How much packaging is left?', status: 'ongoing', createdAt: iso(300), dueDate: null,
  createdBy: person(RINA), people: [person(RINA), MEP, person(DEDI)], departments: ['Marketing', 'ICT', 'PPIC'],
  posts: [post(1, RINA, 'Dedi, how much packaging is left?', 200), post(2, DEDI, 'About three months of stock.', 100)], asks: [], files: [], solvedAt: null, solvedBy: null,
  readUpTo: iso(0), pinnedPostId: null, seen: { seen: 3, total: 3, notYet: [], seenIds: [] }, resolution: { points: [], agreed: [], lastChange: null, history: [] },
  requests: [], canSolve: true, mentionNames: {} };
const LIST_ITEM = { id: TOPIC, kind: 'change', title: TOPIC_DTO.title, status: 'ongoing', createdAt: TOPIC_DTO.createdAt, lastActivityAt: iso(100), dueDate: null, solvedAt: null,
  createdBy: person(RINA), people: TOPIC_DTO.people, departmentCount: 3, replies: 2, unread: false, waitingForMe: true, meLate: false, waitingFor: [], lateFor: [],
  lastAuthor: 'Dedi', lastPreview: 'About three months of stock.', overdue: false, requests: 0, files: [] };
const ROOMS = [
  { id: ROOM_DM, type: 'dm', name: null, recipientNik: `${SECRET}-0003`, recipientName: DEDI.name, lastMessage: 'ok', lastMessageAt: iso(10), unreadCount: 0, isMuted: false,
    isArchived: false, isPinned: false, presenceStatus: 'off', hasDraft: false, hasUnreadMention: false, muteExpiresAt: null, readReceiptsEnabled: true },
  { id: ROOM_GROUP, type: 'group', name: 'Marketing', recipientNik: null, recipientName: null, lastMessage: 'hi', lastMessageAt: iso(20), unreadCount: 0, isMuted: false,
    isArchived: false, isPinned: false, presenceStatus: null, hasDraft: false, hasUnreadMention: false, muteExpiresAt: null, readReceiptsEnabled: true, avatarColor: '#0f766e' },
];
// A valid 4x4 PNG so the background-image really loads.
const PNG = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAQAAAAECAYAAACp8Z5+AAAAFklEQVR4nGP8z8Dwn4EIwESMolGFyAoBEOQBCX2PVp0AAAAASUVORK5CYII=', 'base64');

(async () => {
  const browser = await chromium.launch({ headless: true, executablePath: process.env.CHROME || undefined });
  const ctx = await browser.newContext({ viewport: { width: 1440, height: 900 } });
  await ctx.addInitScript(() => { try { localStorage.setItem('ipop-theme', 'light'); localStorage.setItem('ipop.refresh', 'r'); } catch {} });
  const page = await ctx.newPage();
  const errors = [], unmocked = [], calls = [];
  page.on('pageerror', e => errors.push(e.message));
  if (process.env.DEBUG_REQ) { page.on('request', r => { const u = new URL(r.url()); if (/^\/(api|hubs)/.test(u.pathname)) console.log('  req', r.method(), u.pathname + u.search); }); page.on('console', m => m.type() === 'error' && console.log('  console', m.text().slice(0, 300))); }
  await page.route('**/api/**', async r => {
    const u = new URL(r.request().url());
    const p = u.pathname, full = p + u.search, body = r.request().postData() || '';
    calls.push(`${r.request().method()} ${full} ${body}`);
    const json = b => r.fulfill({ contentType: 'application/json', body: JSON.stringify(b) });
    if (p === '/api/auth/refresh') return json({ accessToken: 'x.y.z', refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: false });
    if (p === '/api/directory/me') return json(me);
    if (p === '/api/me/permissions') return json(['hub.use']);
    if (p === '/api/photos') return json(u.searchParams.get('by') === 'id' ? { [RINA.id]: PHOTO_ID, [ME.id]: PHOTO_ID, } : {});
    if (p.startsWith('/api/photos/')) return r.fulfill({ contentType: 'image/png', body: PNG });
    if (p === '/api/me/badges') return json({});
    if (p.startsWith('/api/me/ui-prefs/')) return r.fulfill({ contentType: 'application/json', body: 'null' });
    if (p === '/api/hub/topics') return json({ topics: [LIST_ITEM], counts: { mine: 0, new: 0, ongoing: 1, solved: 0 } });
    if (p === `/api/hub/topics/${TOPIC}`) return json(TOPIC_DTO);
    if (p === `/api/hub/topics/${TOPIC}/read`) return json(true);
    if (p === '/api/hub/people/dm-recipients') return json({ [ROOM_DM]: DEDI.id });
    if (p === '/api/hub/people/suggested' || p === '/api/hub/projects') return json([]);
    if (p === '/api/chat/rooms' || p === '/api/chat/rooms/search') {
      const tab = u.searchParams.get('tab'), items = tab === 'groups' ? ROOMS.filter(x => x.type !== 'dm') : tab === 'direct' ? ROOMS.filter(x => x.type === 'dm') : ROOMS;
      return json({ items, totalCount: items.length, page: 1, pageSize: 20 });
    }
    if (p === '/api/me/tutorials') return json({});
    if (/^\/api\/(notifications|badges|presence|calls)/.test(p) || p.startsWith('/api/chat/')) return json(p.endsWith('/unread') || p.includes('badge') ? { count: 0 } : []);
    unmocked.push(p);
    return json([]);
  });

  const bg = async sel => page.$$eval(sel, els => els.map(e => ({ style: e.getAttribute('style') || '', text: e.textContent.trim() })));

  await page.goto(`${BASE}/hub`);
  try { await page.waitForSelector('.hb-row .pav', { timeout: 60000 }); }
  catch (e) { if (OUT) await page.screenshot({ path: `${OUT}/hub-fail.png` }); console.log((await page.innerText('body')).slice(0, 400)); throw e; }
  if (OUT) await page.screenshot({ path: `${OUT}/hub-list.png` });

  // 1. List row: Rina has a photo (by user id), Dedi has none (initials on the id colour).
  // The photo map (/api/photos?by=id) is loaded by the shell in parallel, so it may land after the first draw: every avatar redraws.
  const photoOn = sel => page.waitForFunction(([s, id]) => [...document.querySelectorAll(s)].some(e => (e.getAttribute('style') || '').includes(id)), [sel, PHOTO_ID], { timeout: 20000 });
  await photoOn('.hb-row .pav');
  const rowAvatars = await bg('.hb-row .pav');
  assert.ok(rowAvatars.length >= 1, 'the list row draws avatars');
  const rinaRow = rowAvatars[0];
  assert.match(rinaRow.style, new RegExp(`/api/photos/${PHOTO_ID}`), `the starter's photo comes from the id map: ${rinaRow.style}`);

  // 2. Real click on the row opens the thread: author avatars again, same photo; Dedi keeps initials.
  await page.click('.hb-row');
  await page.waitForSelector('.hb-post .pav', { timeout: 30000 });
  await photoOn('.hb-post .pav');
  const postAvatars = await bg('.hb-post .pav');
  assert.ok(postAvatars.some(a => a.style.includes(`/api/photos/${PHOTO_ID}`)), 'Rina\'s post avatar shows her photo');
  const dedi = postAvatars.find(a => a.text === 'DP');
  assert.ok(dedi && !dedi.style.includes('url('), `Dedi has no photo, so initials only: ${dedi && dedi.style}`);
  const colour = s => (s.match(/background:\s*([^;]+?)(?:\s+url|;|$)/) || [])[1];
  const dediAgain = (await bg('.hb-stack .pav')).find(a => a.text === 'DP');
  assert.ok(dediAgain, 'Dedi is also in the people stack');
  assert.equal(colour(dediAgain.style), colour(dedi.style), 'the same person gets the same colour everywhere (user id key)');
  if (OUT) await page.screenshot({ path: `${OUT}/hub-thread.png` });

  // 3. Share to Chat: the direct chat avatar comes from the user id of dm-recipients (Dedi: initials, the id colour), never from the NIK.
  await page.click('button[aria-label="Share to Chat"]');
  await page.waitForSelector('.hb-pr .pav', { timeout: 30000 });
  await page.waitForFunction(() => [...document.querySelectorAll('.hb-pr .pav')].length >= 1);
  assert.ok(calls.some(c => c.startsWith('POST /api/hub/people/dm-recipients') && c.includes(ROOM_DM)), 'share dialog asked for the direct chat recipients');
  const shareDedi = (await bg('.hb-pr .pav')).find(a => a.text === 'DP');
  assert.ok(shareDedi, 'the DM avatar draws Dedi');
  assert.equal(colour(shareDedi.style), colour(dedi.style), 'the DM avatar has Dedi\'s id colour, not a NIK colour');
  if (OUT) await page.screenshot({ path: `${OUT}/hub-share.png` });
  await page.keyboard.press('Escape');

  // 4. New topic: my own avatar uses my user id (photo from the id map).
  await page.click('.hb-btn.pri:has-text("New topic")');
  await page.waitForSelector('.hb-nt-grid .pav', { timeout: 30000 });
  await photoOn('.hb-nt-grid .pav');
  const mine = (await bg('.hb-nt-grid .pav'))[0];
  assert.match(mine.style, new RegExp(`/api/photos/${PHOTO_ID}`), `my avatar comes from the id map: ${mine.style}`);
  if (OUT) await page.screenshot({ path: `${OUT}/hub-new.png` });

  // 5. No NIK on screen or in any request, and the NIK-keyed photo map was never requested.
  const html = await page.content();
  assert.ok(!html.includes(SECRET), 'no NIK in the page');
  assert.ok(!calls.some(c => c.includes(SECRET)), 'no NIK in any request');
  assert.ok(!calls.some(c => /GET \/api\/photos(\s|$)/.test(c)), `the legacy /api/photos map was requested:\n${calls.filter(c => c.includes('/api/photos')).join('\n')}`);
  assert.ok(calls.some(c => c.startsWith('GET /api/photos?by=id')), 'the id photo map was requested');
  assert.deepEqual(errors, [], `page errors: ${errors.join(' | ')}`);
  // Shell calls (news popup, mail labels, timer, push) are not under test; every Hub, chat and photo call is mocked.
  const hubUnmocked = unmocked.filter(p => /^\/api\/(hub|chat|photos)/.test(p));
  assert.deepEqual(hubUnmocked, [], `unmocked API calls: ${hubUnmocked.join(', ')}`);
  console.log('hub-avatars: OK');
  await browser.close();
})().catch(e => { console.error(e); process.exit(1); });
