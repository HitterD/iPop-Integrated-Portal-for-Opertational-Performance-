// The shell's error card must never replace the page the user moved TO (iPop Calendar review of #138): the Dashboard's
// /api/dashboard answers slowly and with a broken body; the user is already on /calendar by then and MainLayout has already
// called Recover() on its ErrorBoundary. The late JsonException used to find that same boundary and replace the Calendar with
// "An error occurred in this view". The boundary is now per page (RouteErrorBoundary), so the old one leaves with its page.
// A page that really fails while it is the active one still shows the card, and "Try again" still works.
// Real Chromium, real sidebar click, API mocked in the browser (nothing real is touched).
// Needs the Web app served somewhere: BASE=http://127.0.0.1:5173 (dotnet run --project src/IPop.WebHost --urls ...).
// Run: node tests/shell-route-race.browser.cjs   (needs the `playwright` package; PW_CHROMIUM=<chrome.exe> uses an installed one;
// CPU_SLOWDOWN=4 runs with a throttled CPU)
const { chromium } = require('playwright');
const assert = require('node:assert/strict');

const BASE = process.env.BASE || 'http://127.0.0.1:5173';
const ME = { nik: '0001', name: 'Demo User', position: 'Engineer', department: 'ICT', departmentCode: 'ICT', site: 'HQ', siteCode: 'HQ',
  manager: null, email: 'demo@example.test', extension: null, location: null, status: 'online', roles: [] };
const DICTS = ['/api/photos', '/api/me/badges', '/api/me/tutorials', '/api/calendar/settings', '/api/calls/config'];
const CARD = ':text("An error occurred in this view")';

// `dashboard` decides what /api/dashboard does: a function that gets the route and answers it later (or never).
async function newPage(browser, dashboard) {
  const ctx = await browser.newContext({ viewport: { width: 1440, height: 900 } });
  await ctx.addInitScript(() => { try { localStorage.setItem('ipop-theme', 'light'); localStorage.setItem('ipop.refresh', 'r'); localStorage.setItem('ipop.onboarding', '1'); } catch {} });
  const page = await ctx.newPage();
  if (+process.env.CPU_SLOWDOWN > 1) await (await ctx.newCDPSession(page)).send('Emulation.setCPUThrottlingRate', { rate: +process.env.CPU_SLOWDOWN });
  await page.route('**/api/**', r => {
    const p = new URL(r.request().url()).pathname;
    const json = body => r.fulfill({ contentType: 'application/json', body: JSON.stringify(body) });
    if (p === '/api/auth/refresh') return json({ accessToken: 'x.y.z', refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 24 * 3600e3).toISOString(), mustChangePassword: false });
    if (p === '/api/directory/me') return json(ME);
    if (p === '/api/dashboard') return dashboard(r);
    if (p === '/api/dashboard/online') return r.fulfill({ status: 404, body: '' });
    if (p.startsWith('/api/me/ui-prefs/')) return r.fulfill({ status: 204, body: '' });
    if (DICTS.includes(p)) return json({});
    return json([]);
  });
  return page;
}

const sidebarLink = (page, href) => page.locator(`.sidebar a[href="${href}"], .sidebar a[href="/${href}"]`).first();
const calendarShown = page => page.locator('#cal-grid-scroll').waitFor({ timeout: 30000 });
const sleep = ms => new Promise(r => setTimeout(r, ms));

(async () => {
  const browser = await chromium.launch(process.env.PW_CHROMIUM ? { executablePath: process.env.PW_CHROMIUM } : {});
  try {
    // 1. Dashboard load is held, the user clicks Calendar, THEN the dashboard answers with a broken body.
    {
      let held;
      const requested = new Promise(res => { held = { res }; });
      const page = await newPage(browser, r => { held.route = r; held.res(); });   // never answered by the mock itself
      await page.goto(`${BASE}/dashboard`);
      await requested;                                       // the page is waiting on /api/dashboard
      await sidebarLink(page, 'calendar').click();
      await calendarShown(page);
      await held.route.fulfill({ status: 200, contentType: 'application/json', body: '{"broken": ' });   // arrives after Recover()
      await sleep(2500);                                     // plenty for the failed task to reach the boundary
      assert.equal(await page.locator('#cal-grid-scroll').count(), 1, 'the Calendar is still on screen');
      assert.equal(await page.locator(CARD).count(), 0, 'no error card over the Calendar');
      await page.context().close();
    }

    // 2. The page you are on really fails: the card shows, and Try again brings the page back.
    {
      let fail = true;
      const page = await newPage(browser, r => fail
        ? r.fulfill({ status: 200, contentType: 'application/json', body: '{"broken": ' })
        : r.fulfill({ status: 404, body: '' }));
      await page.goto(`${BASE}/dashboard`);
      await page.locator(CARD).waitFor({ timeout: 30000 });
      fail = false;
      await page.locator('button', { hasText: 'Try again' }).click();
      await page.locator(CARD).waitFor({ state: 'detached', timeout: 30000 });
      await page.context().close();
    }
    console.log('shell route race: ok');
  } finally { await browser.close(); }
})().catch(e => { console.error(e); process.exit(1); });
