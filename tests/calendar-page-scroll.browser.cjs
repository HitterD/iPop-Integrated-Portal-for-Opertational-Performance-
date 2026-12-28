// BIGIS 173: opening / using Calendar must never scroll the WHOLE page (sidebar + grid shifted up, bottom half empty grey).
// Cause: the rail's hidden source checkboxes were position:absolute with no positioned ancestor, so they escaped the rail's
// scroll clip and stretched the viewport's scrollable area; focusing one (click, Tab) scrolled the viewport.
// Real Chromium on the real Web app, API mocked in the browser (nothing real is touched), so CI can run it.
//
// The clock is pinned to 10:00 in Asia/Jakarta (inside the 08:00-17:00 working day) before the app boots. The hour grid opens at
// the working day, or one hour before "now" outside it, which is 0 at 00:00-01:00: a real clock made `scrollTop > 0` fail then.
// Everything the mock hands out (token expiry, feed dates) is derived from that pinned clock, never from Node's real one.
// Every mocked body must also have the shape the app reads: a wrong one throws inside whichever page is open (the Dashboard
// after `goto('/')`), and a throw that lands after the sidebar click replaces the Calendar with the layout's error card.
//
// Needs the Web app served somewhere: BASE=http://127.0.0.1:5173 (dotnet run --project src/IPop.WebHost --urls ...).
// SHOT_DIR=<dir> also saves screenshots. Run: node tests/calendar-page-scroll.browser.cjs   (needs the `playwright` package;
// PW_CHROMIUM=<path to chrome.exe> to use an already-installed browser; CPU_SLOWDOWN=4 to run with a throttled CPU)
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');

const BASE = process.env.BASE || 'http://127.0.0.1:5173';
const SHOT = process.env.SHOT_DIR;
if (SHOT) fs.mkdirSync(SHOT, { recursive: true });

const ME = { nik: '0001', name: 'Demo User', position: 'Engineer', department: 'ICT', departmentCode: 'ICT', site: 'HQ', siteCode: 'HQ',
  manager: null, email: 'demo@example.test', extension: null, location: null, status: 'online', roles: [] };
const DICTS = ['/api/photos', '/api/me/badges', '/api/me/tutorials', '/api/calendar/settings', '/api/calls/config'];

const TZ = 'Asia/Jakarta';
// Today's date in TZ at 10:00 there (fixed offset +07:00, Jakarta has no DST). This is the browser's pinned "now".
const workingHours = () => new Date(`${new Intl.DateTimeFormat('en-CA', { timeZone: TZ }).format(new Date())}T10:00:00+07:00`);

// Six one-hour events from the day before yesterday to the day after tomorrow, at 09:00..14:00 Jakarta time.
function feed(now) {
  return [0, 1, 2, 3, 4, 5].map(i => {
    const s = new Date(now.getTime() + (i - 2) * 24 * 3600e3 + (9 + i - 10) * 3600e3);
    return { id: 'e' + i, source: 'event', kind: 'event', title: 'Event ' + i, startAt: s.toISOString(), endAt: new Date(s.getTime() + 3600e3).toISOString(),
      allDay: false, url: null, subtitle: null, eventId: `00000000-0000-4000-8000-00000000000${i}`, meetingId: null, rsvp: null, canEdit: true,
      location: null, link: null, visibility: 'busy', ownerNik: '0001' };
  });
}

async function newPage(browser, viewport) {
  const ctx = await browser.newContext({ viewport, timezoneId: TZ });
  const now = workingHours();
  await ctx.clock.setFixedTime(now);   // Date.now() / new Date() only; timers keep running
  await ctx.addInitScript(() => { try { localStorage.setItem('ipop-theme', 'light'); localStorage.setItem('ipop.refresh', 'r'); localStorage.setItem('ipop.onboarding', '1'); } catch {} });
  const page = await ctx.newPage();
  // CPU_SLOWDOWN=4 makes this machine as slow as a busy CI runner, where the click below used to land mid-load.
  if (+process.env.CPU_SLOWDOWN > 1) await (await ctx.newCDPSession(page)).send('Emulation.setCPUThrottlingRate', { rate: +process.env.CPU_SLOWDOWN });
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  page.on('console', m => { if (m.type() === 'error' && /ErrorBoundary/.test(m.text())) errors.push(m.text().split('\n').slice(0, 2).join(' ')); });
  await page.route('**/api/**', r => {
    const p = new URL(r.request().url()).pathname;
    const json = body => r.fulfill({ contentType: 'application/json', body: JSON.stringify(body) });
    // A day past the pinned clock: the app refreshes a token that expires within a minute of "now", so a lifetime counted from
    // Node's real clock (an hour from 00:30 UTC is before the pinned 03:00 UTC) would mean a refresh before every request.
    if (p === '/api/auth/refresh') return json({ accessToken: 'x.y.z', refreshToken: 'r', accessTokenExpiresAt: new Date(now.getTime() + 24 * 3600e3).toISOString(), mustChangePassword: false });
    if (p === '/api/directory/me') return json(ME);
    if (p === '/api/calendar/feed') return json(feed(now));
    // Nothing stored / nothing to show, as the API answers an account with no saved prefs: the app reads `dash-order` and `tabs` as
    // string[], `notif-card` and `xmas` as strings, and /api/dashboard as a DashboardDto; `{}` or `[]` is the wrong shape for all of them.
    if (p.startsWith('/api/me/ui-prefs/')) return r.fulfill({ status: 204, body: '' });
    if (p === '/api/dashboard' || p === '/api/dashboard/online') return r.fulfill({ status: 404, body: '' });
    if (DICTS.includes(p)) return json({});
    return json([]);
  });
  return { page, errors };
}

// The hour grid, or a failure that names its cause: if the layout's error card replaced the page the grid will never come.
async function gridShown(page, timeout) {
  const first = page.locator('#cal-grid-scroll, :text("An error occurred in this view")').first();
  await first.waitFor({ timeout });
  assert.equal(await page.locator('#cal-grid-scroll').count(), 1, 'the layout shows its error card instead of the calendar');
}

// Waits on what the page really shows, never on a fixed delay (CI runners are slow).
const range = page => page.locator('.cal-range').innerText();
async function showView(page, v) {
  await page.locator('.cal-seg [role="tab"]', { hasText: new RegExp(`^${v}$`) }).click();
  await page.locator('.cal-seg [role="tab"][aria-selected="true"]', { hasText: new RegExp(`^${v}$`) }).waitFor();
  if (v === 'Month') await page.locator('#cal-month').waitFor();
  else if (v === 'Agenda') await page.locator('.cal-agenda').waitFor();
  else await page.waitForFunction(() => (document.getElementById('cal-grid-scroll')?.scrollTop || 0) > 0, null, { timeout: 15000 });
  if (v === 'Month' || v === 'Agenda') await page.locator('#cal-grid-scroll').waitFor({ state: 'detached' });
  else await page.locator('#cal-month, .cal-agenda').waitFor({ state: 'detached' });
}

// Everything that could carry the page: the viewport itself, html, body, the shell and every layout ancestor of the grid.
const measure = () => {
  const m = el => el ? { top: Math.round(el.getBoundingClientRect().top), st: Math.round(el.scrollTop), sh: el.scrollHeight, ch: el.clientHeight } : null;
  const q = s => document.querySelector(s);
  return { y: window.scrollY, docST: document.documentElement.scrollTop, bodyST: document.body.scrollTop, innerH: innerHeight, innerW: innerWidth,
    docSH: document.documentElement.scrollHeight, docSW: document.documentElement.scrollWidth,
    shell: m(q('.shell')), page: m(q('.cal-page')), main: m(q('.cal-main')), sidebar: m(q('.sidebar')), grid: m(q('#cal-grid-scroll')) };
};

async function assertPageStill(page, label, { grid = false } = {}) {
  const s = await page.evaluate(measure);
  assert.equal(s.y, 0, `${label}: window.scrollY`);
  assert.equal(s.docST, 0, `${label}: documentElement.scrollTop`);
  assert.equal(s.bodyST, 0, `${label}: body.scrollTop`);
  assert.ok(s.docSH <= s.innerH, `${label}: the document has nothing to scroll vertically (scrollHeight ${s.docSH} > ${s.innerH})`);
  assert.ok(s.docSW <= s.innerW, `${label}: the document has nothing to scroll sideways (scrollWidth ${s.docSW} > ${s.innerW})`);
  for (const k of ['shell', 'page', 'main', 'sidebar']) if (s[k]) assert.equal(s[k].st, 0, `${label}: ${k}.scrollTop`);
  if (s.shell) assert.ok(s.shell.sh <= s.shell.ch, `${label}: the shell has nothing to scroll (${s.shell.sh} > ${s.shell.ch})`);
  if (s.sidebar) assert.equal(s.sidebar.top, 0, `${label}: sidebar stays at the top`);
  if (grid) { assert.ok(s.grid, `${label}: hour grid present`); assert.ok(s.grid.st > 0, `${label}: the hour grid itself scrolled to the working day (${s.grid.st})`); }
  return s;
}

(async () => {
  const browser = await chromium.launch(process.env.PW_CHROMIUM ? { executablePath: process.env.PW_CHROMIUM } : {});
  const shot = (page, name) => SHOT ? page.screenshot({ path: `${SHOT}/${name}.png` }) : null;
  try {
    for (const [w, h, name] of [[1440, 900, 'desktop'], [1280, 720, 'small'], [1280, 800, 'pwa']]) {
      const { page, errors } = await newPage(browser, { width: w, height: h });
      const tag = `${name} ${w}x${h}`;
      await page.goto(`${BASE}/calendar`);
      await gridShown(page, 60000);
      await page.waitForFunction(() => document.getElementById('cal-grid-scroll').scrollTop > 0, null, { timeout: 15000 });
      await assertPageStill(page, `${tag} open`, { grid: true });
      await shot(page, `${name}-1-open`);

      // The owner's trigger: focusing a source checkbox deep in the rail (click on its label, Tab, focus()).
      const boxes = page.locator('.cal-source input');
      const n = await boxes.count();
      assert.ok(n >= 6, `${tag}: the rail lists the sources (${n})`);
      await page.evaluate(() => { const i = [...document.querySelectorAll('.cal-source input')].pop(); i.focus(); });
      await assertPageStill(page, `${tag} focus last source`, { grid: true });
      await page.evaluate(() => document.querySelector('.cal-source input').focus());
      for (let i = 0; i < n; i++) { await page.keyboard.press('Tab'); }
      await assertPageStill(page, `${tag} Tab through the rail`, { grid: true });
      await page.locator('.cal-rail').evaluate(r => { r.scrollTop = r.scrollHeight; });
      await page.locator('.cal-source').last().click();   // toggles Holidays, focuses its checkbox
      await assertPageStill(page, `${tag} click the last source`, { grid: true });
      await page.locator('.cal-source').last().click();
      await shot(page, `${name}-2-rail-bottom`);

      // Every view, Today and the period arrows.
      for (const v of ['Day', 'Week', 'Month', 'Agenda', 'Week']) {
        await showView(page, v);
        await assertPageStill(page, `${tag} view ${v}`, { grid: v === 'Day' || v === 'Week' });
      }
      const thisWeek = await range(page);
      await page.locator('.cal-nav button[aria-label="Next"]').click();
      await page.waitForFunction(t => document.querySelector('.cal-range').innerText !== t, thisWeek);   // the header moved to the next week
      await page.waitForFunction(() => (document.getElementById('cal-grid-scroll')?.scrollTop || 0) > 0, null, { timeout: 15000 });
      await assertPageStill(page, `${tag} next period`, { grid: true });
      await page.locator('.cal-today').click();
      await page.waitForFunction(t => document.querySelector('.cal-range').innerText === t, thisWeek);   // and back
      await page.waitForFunction(() => (document.getElementById('cal-grid-scroll')?.scrollTop || 0) > 0, null, { timeout: 15000 });
      await assertPageStill(page, `${tag} Today`, { grid: true });
      await shot(page, `${name}-3-after`);

      // Navigating from another page by the sidebar link.
      await page.goto(`${BASE}/`);
      await page.waitForSelector('.sidebar a[href="calendar"], .sidebar a[href="/calendar"]', { timeout: 60000 });
      await page.locator('.sidebar a[href="calendar"], .sidebar a[href="/calendar"]').first().click();
      await gridShown(page, 30000);
      await page.waitForFunction(() => document.getElementById('cal-grid-scroll').scrollTop > 0, null, { timeout: 15000 });
      await assertPageStill(page, `${tag} via sidebar`, { grid: true });
      await page.setViewportSize({ width: w, height: h - 60 });   // resize
      // Settled: .cal-page is calc(100vh - 96px) (min 520px) and the sidebar's own height transition has finished.
      await page.waitForFunction(([hh]) => innerHeight === hh && Math.round(document.querySelector('.cal-page').getBoundingClientRect().height) === Math.max(hh - 96, 520)
        && document.querySelector('.sidebar').getBoundingClientRect().bottom <= hh, [h - 60]);
      await assertPageStill(page, `${tag} resized`, { grid: true });
      assert.deepEqual(errors, [], `${tag}: no uncaught errors`);
      await page.close();
    }

    // Phone.
    {
      const { page, errors } = await newPage(browser, { width: 390, height: 844 });
      await page.goto(`${BASE}/calendar`);
      await page.waitForSelector('.m-calendar-screen', { timeout: 60000 });
      const skip = page.locator('.m-onboarding header button', { hasText: 'Skip' });
      if (await skip.waitFor({ timeout: 4000 }).then(() => true, () => false)) await skip.click();
      await page.locator('.m-calendar-day').first().waitFor();   // the week strip is drawn
      await assertPageStill(page, 'phone open');
      await page.locator('button[aria-label="Calendar options"]').click();   // the phone's options sheet lists the sources too
      await page.getByText('Calendar options', { exact: true }).waitFor();   // the sheet is open
      await page.evaluate(() => { const i = [...document.querySelectorAll('.cal-source input')].pop(); i && i.focus(); });
      await assertPageStill(page, 'phone focus last source');
      await shot(page, 'phone-1-open');
      assert.deepEqual(errors, [], 'phone: no uncaught errors');
    }
    console.log('calendar page scroll: ok');
  } finally { await browser.close(); }
})().catch(e => { console.error(e); process.exit(1); });
