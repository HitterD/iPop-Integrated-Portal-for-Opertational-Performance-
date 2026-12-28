// Office rule: NIK is admin-only, so /api/calendar/person/{id} sends `nik: null` to everyone else. The page once crashed for them
// (PLinks.Chat(null) threw while rendering the header). Real Chromium on the real Web app, API mocked in the browser, a NON-ADMIN
// viewer: the person page must render with 0 uncaught errors and 0 console errors, and Chat / Follow / Ask / Invite must all work
// by the user id (no NIK ever appears in a request or in the address bar).
//
// Needs the Web app served somewhere: BASE=http://127.0.0.1:5173. Run: node tests/calendar-person-nonadmin.browser.cjs
// (needs the `playwright` package; PW_CHROMIUM=<path to chrome.exe> to use an already-installed browser; SHOT_DIR=<dir> saves screenshots)
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');

const BASE = process.env.BASE || 'http://127.0.0.1:5173';
const SHOT = process.env.SHOT_DIR;
if (SHOT) fs.mkdirSync(SHOT, { recursive: true });

const PID = '5b1c0d6e-3f2a-4c55-9a0e-7d1f2b3c4d5e';
const OWNER_NIK = 'SECRET-NIK-4711';
const ME = { nik: '0001', name: 'Demo User', position: 'Engineer', department: 'ICT', departmentCode: 'ICT', site: 'HQ', siteCode: 'HQ',
  manager: null, email: 'demo@example.test', extension: null, location: null, status: 'online', roles: [] };
const DICTS = ['/api/photos', '/api/me/badges', '/api/me/tutorials', '/api/calendar/settings', '/api/calls/config'];

// Next Tuesday, so the busy block is on a weekday whatever today is.
const day = new Date(); day.setHours(0, 0, 0, 0); day.setDate(day.getDate() + ((9 - day.getDay()) % 7 || 7));
const ymd = `${day.getFullYear()}-${String(day.getMonth() + 1).padStart(2, '0')}-${String(day.getDate()).padStart(2, '0')}`;
const at = h => { const d = new Date(day); d.setHours(h); return d.toISOString(); };

(async () => {
  const browser = await chromium.launch(process.env.PW_CHROMIUM ? { executablePath: process.env.PW_CHROMIUM } : {});
  const ctx = await browser.newContext({ viewport: { width: 1440, height: 900 } });
  await ctx.addInitScript(() => { try { localStorage.setItem('ipop-theme', 'light'); localStorage.setItem('ipop.refresh', 'r'); localStorage.setItem('ipop.onboarding', '1'); } catch {} });
  const page = await ctx.newPage();
  const pageErrors = [], consoleErrors = [], calls = [];
  page.on('pageerror', e => pageErrors.push(e.message));
  page.on('console', m => { if (m.type() === 'error') consoleErrors.push(m.text()); });
  await page.route('**/api/**', r => {
    const u = new URL(r.request().url()), p = u.pathname, method = r.request().method();
    calls.push({ method, path: p + u.search, body: r.request().postData() || '' });
    const json = (body, status = 200) => r.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
    if (p === '/api/auth/refresh') return json({ accessToken: 'x.y.z', refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: false });
    if (p === '/api/directory/me') return json(ME);
    if (p.startsWith('/api/calendar/person/')) return json({ nik: null, name: 'Rina Owner', department: 'ICT', site: 'HQ', access: null,
      accessLabel: "You can see when they're busy", following: false, self: false, nowBusyUntil: null, nextBusyAt: null, id: PID, leave: null });
    // Item 240 step B: rows name the person by userId; nik is admin-only (null here).
    if (p === '/api/calendar/people') return json([{ nik: null, userId: PID, id: 'event:1', startAt: at(10), endAt: at(11), allDay: false, tentative: false, visibility: 'busy', title: null, location: null, meetingId: null, type: null }]);
    if (p === '/api/calendar/others') return json(method === 'POST' ? [{ nik: null, userId: PID, name: 'Rina Owner', department: 'ICT', color: 'a', isVisible: true, access: null }] : []);
    if (p === `/api/calendar/people/${PID}/ask`) return json({ sent: true });
    if (p === '/api/calendar/feed') return json([]);
    if (p === '/api/me/ui-prefs/xmas' || p === '/api/me/ui-prefs/notif-card') return json('off');   // string prefs
    if (p === '/api/me/ui-prefs/tabs') return json([]);
    if (DICTS.includes(p) || p.startsWith('/api/me/ui-prefs/')) return json({});
    return json([]);
  });
  const shot = name => SHOT ? page.screenshot({ path: `${SHOT}/${name}.png` }) : null;

  try {
    await page.goto(`${BASE}/calendar/person/${PID}?date=${ymd}`);
    await page.waitForSelector('.cal-who', { timeout: 60000 });
    assert.match(await page.locator('.cal-who').innerText(), /Rina Owner/, 'the header names the person');
    await page.waitForSelector('.cal-event, .cal-chip', { timeout: 30000 });
    await shot('1-person-page');

    // Chat link: id-based token, never null/undefined/NIK.
    const chat = await page.locator('.cal-who a.cal-btn', { hasText: 'Chat' }).getAttribute('href');
    assert.match(chat, /^\/chat\?p=p[0-9a-f]+$/, `Chat href is a token (${chat})`);

    // Ask to see details from the Busy block's popover.
    await page.locator('.cal-event, .cal-chip').first().click();
    await page.locator('.cal-bp-ask').click();
    await page.waitForFunction(() => document.querySelector('.cal-bp-ask')?.disabled === true || /Asked/.test(document.querySelector('.cal-bp-ask')?.innerText || ''));
    assert.ok(calls.some(c => c.method === 'POST' && c.path === `/api/calendar/people/${PID}/ask`), 'Ask goes out by user id');
    await page.locator('.cal-pop-backdrop').click({ position: { x: 5, y: 5 } });   // click away closes the popover
    await page.locator('.cal-pop-backdrop').waitFor({ state: 'detached' });

    // Follow by id.
    await page.locator('.cal-follow').click();
    await page.waitForFunction(() => document.querySelector('.cal-follow')?.getAttribute('aria-pressed') === 'true');
    const follow = calls.find(c => c.method === 'POST' && c.path === '/api/calendar/others');
    assert.equal(JSON.parse(follow.body).userId, PID, 'Follow sends the user id');
    assert.ok(calls.some(c => c.path.startsWith('/api/calendar/people?userIds=' + PID)), 'busy blocks are asked for by user id');

    // Invite: the person ends up in the new meeting. (The "in your Calendars list" toast sits over the header until it fades.)
    await page.mouse.move(5, 400);
    await page.locator('.toast').first().waitFor({ state: 'detached', timeout: 30000 });
    await page.locator('.cal-who .cal-btn.primary').click();
    await page.waitForFunction(() => location.pathname === '/calendar', null, { timeout: 15000 });
    await page.waitForFunction(() => /Rina Owner/.test(document.body.innerText) && document.querySelector('.cal-drawer, .cal-form, [role="dialog"]'), null, { timeout: 15000 });
    await shot('2-invite');

    // Chat click lands on /chat without a crash.
    await page.goto(`${BASE}/calendar/person/${PID}?date=${ymd}`);
    await page.waitForSelector('.cal-who');
    await page.locator('.cal-who a.cal-btn', { hasText: 'Chat' }).click();
    await page.waitForFunction(() => location.pathname === '/chat', null, { timeout: 15000 });

    const sent = JSON.stringify(calls) + page.url();
    assert.ok(!sent.includes(OWNER_NIK), 'the NIK never appears in a request or in the address');
    assert.deepEqual(pageErrors, [], 'no uncaught Blazor/page errors');
    // The only noise: the static test host has no SignalR hubs, so POST /hubs/*/negotiate answers 405.
    const real = consoleErrors.filter(e => !/Failed to load resource: the server responded with a status of 405/.test(e));
    assert.deepEqual(real, [], 'no console errors');
    console.log(`ok: non-admin person page rendered; Chat, Ask, Follow and Invite work; ${pageErrors.length} page errors, ${real.length} console errors`);
  } catch (e) {
    await shot('failure');
    console.error('page errors:', pageErrors, 'console errors:', consoleErrors, 'api paths:', [...new Set(calls.map(c => c.method + ' ' + c.path.split('?')[0]))]);
    throw e;
  } finally {
    await browser.close();
  }
})().catch(e => { console.error(e); process.exit(1); });
