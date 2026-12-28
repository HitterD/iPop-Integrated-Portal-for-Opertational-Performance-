// BIGIS 203: the Calendar event detail drawer (a meeting with many invited people) must scroll, keep its Going / Maybe / Can't go
// header in view, and keep "Open in Chat" inside the drawer. Cause: .mk-detail clips its corners with overflow:hidden, which makes
// its flex min-height 0, so in the drawer's column body it shrank to the drawer's height and cut People off (the body, which is
// the scroller, never had anything to scroll). Fix in meeting-kit.css: flex:none + overflow:clip, sticky band, sticky footer.
// Real Chromium on the real Web app, API mocked in the browser (nothing real is touched), so CI can run it.
//
// Needs the Web app served somewhere: BASE=http://127.0.0.1:5173 (dotnet run --project src/IPop.WebHost --urls ...).
// SHOT_DIR=<dir> also saves screenshots. Run: node tests/calendar-detail-scroll.browser.cjs   (needs the `playwright` package;
// PW_CHROMIUM=<path to chrome.exe> to use an already-installed browser)
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');

const BASE = process.env.BASE || 'http://127.0.0.1:5173';
const SHOT = process.env.SHOT_DIR;
if (SHOT) fs.mkdirSync(SHOT, { recursive: true });

const ME_ID = '11111111-1111-4111-8111-000000000001';
const ME = { nik: '0001', name: 'Demo User', position: 'Engineer', department: 'ICT', departmentCode: 'ICT', site: 'HQ', siteCode: 'HQ', userId: ME_ID,
  manager: null, email: 'demo@example.test', extension: null, location: null, status: 'online', roles: [] };
const EV = '00000000-0000-4000-8000-000000000001', MT = '00000000-0000-4000-8000-0000000000aa', ROOM = '00000000-0000-4000-8000-0000000000bb';
const NAMES = ['Demo User', 'Budi Santoso', 'Citra Dewi', 'Dedi Kurniawan', 'Eka Putri', 'Fajar Nugroho', 'Gita Sari', 'Hendra Wijaya', 'Indah Lestari', 'Joko Susilo', 'Kartika Ayu', 'Lukman Hakim', 'Maya Anggraini', 'Nanda Pratama'];
const RSVPS = ['accept', 'accept', 'accept', 'none', 'none', 'none', 'none', 'decline', 'decline', 'maybe', 'none', 'none', 'accept', 'none'];

// Tomorrow 10:00 (never "ended", so the answer bar is always there).
const start = (() => { const d = new Date(); d.setHours(10, 0, 0, 0); d.setDate(d.getDate() + 1); return d; })();
const iso = d => d.toISOString();
const day = start.toISOString().slice(0, 10);

const feed = () => [{ id: 'e1', source: 'event', kind: 'event', title: 'ALPHIN CUTI', startAt: iso(start), endAt: iso(new Date(+start + 3600e3)), allDay: false, url: null, subtitle: null,
  eventId: EV, meetingId: MT, rsvp: 'accept', canEdit: false, location: 'Ruang Meeting Lt 3', link: null, visibility: 'busy', ownerNik: null, meetingKind: 'inperson' }];
const detail = () => ({ id: EV, title: 'ALPHIN CUTI', startAt: iso(start), endAt: iso(new Date(+start + 3600e3)), allDay: false, location: 'Ruang Meeting Lt 3', link: null,
  notes: 'Cuti Alphin: serah terima pekerjaan.\nMohon konfirmasi kehadiran.', reminderMinutes: 15, roomId: ROOM, roomName: 'ALPHIN CUTI chat', meetingId: MT, meetingStatus: 'scheduled',
  ownerName: 'Alphin Rahman', canEdit: false, visibility: 'busy', ownerNik: '2999', meetingKind: 'inperson',
  attendees: NAMES.map((name, i) => ({ userId: i === 0 ? ME_ID : `22222222-2222-4222-8222-0000000000${String(i).padStart(2, '0')}`, nik: i === 0 ? '0001' : String(2000 + i), name, rsvp: RSVPS[i], respondedBy: null })) });

async function newPage(browser, viewport, touch) {
  const ctx = await browser.newContext({ viewport, hasTouch: touch, isMobile: touch, deviceScaleFactor: touch ? 2 : 1 });
  await ctx.addInitScript(() => { try { localStorage.setItem('ipop-theme', 'light'); localStorage.setItem('ipop.refresh', 'r'); localStorage.setItem('ipop.onboarding', '1'); } catch {} });
  const page = await ctx.newPage();
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  await page.route('**/api/**', r => {
    const p = new URL(r.request().url()).pathname;
    const json = body => r.fulfill({ contentType: 'application/json', body: JSON.stringify(body) });
    if (p === '/api/auth/refresh') return json({ accessToken: 'x.y.z', refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: false });
    if (p === '/api/directory/me') return json(ME);
    if (p === '/api/calendar/feed') return json(feed());
    if (p === `/api/calendar/events/${EV}`) return json(detail());
    if (p.startsWith('/api/me/ui-prefs') || p === '/api/news/videos/popup') return r.fulfill({ status: 204, body: '' });
    if (['/api/photos', '/api/me/badges', '/api/me/tutorials', '/api/calendar/settings', '/api/calls/config'].includes(p)) return json({});
    return json([]);
  });
  return { page, errors };
}

// The drawer's scroller: the sheet body on a phone, the drawer body on desktop. Every rect is read live from the page.
const geo = () => {
  const sc = document.querySelector('.ph-sheet-body') || document.querySelector('.cal-drawer-body');
  const rect = s => { const e = document.querySelector(s); if (!e) return null; const b = e.getBoundingClientRect(); return { top: b.top, bottom: b.bottom, left: b.left, right: b.right }; };
  const rows = [...document.querySelectorAll('.cal-mdetail .prow')];
  const last = rows[rows.length - 1]?.getBoundingClientRect();
  const sr = sc.getBoundingClientRect();
  return { st: sc.scrollTop, sh: sc.scrollHeight, ch: sc.clientHeight, top: sr.top, bottom: Math.min(sr.bottom, innerHeight), drawer: rect('.cal-drawer'), rsvp: rect('.cal-mdetail .rsvp'),
    foot: rect('.cal-mdetail-foot'), chat: rect('.cal-mdetail-foot a'), last: last && { top: last.top, bottom: last.bottom }, rows: rows.length, docSH: document.documentElement.scrollHeight };
};
const inside = (b, g) => b && b.top >= g.top - 0.5 && b.bottom <= g.bottom + 0.5;

// Never a fixed sleep: frames are the clock. Resolves once the scroller's scrollTop held still for 10 frames in a row (a wheel's
// smooth scroll or a touch fling is over); `moved` first waits (up to 1.5 s) for it to leave `from`, since scrolling at an end moves nothing.
const frame = page => page.evaluate(() => new Promise(requestAnimationFrame));
async function settle(page, from) {
  await page.waitForFunction(st => (document.querySelector('.ph-sheet-body') || document.querySelector('.cal-drawer-body')).scrollTop !== st, from, { timeout: 1500 }).catch(() => {});
  await page.evaluate(() => new Promise(done => {
    const el = (document.querySelector('.ph-sheet-body') || document.querySelector('.cal-drawer-body')); let last = -1, still = 0;
    const tick = () => { still = el.scrollTop === last ? still + 1 : 0; last = el.scrollTop; still >= 10 ? done() : requestAnimationFrame(tick); };
    requestAnimationFrame(tick);
  }));
}

// Wheel on desktop; a real finger drag (touchStart/Move/End) on a phone.
async function scrollBy(page, touch, vp, dy) {
  const from = await page.evaluate(() => (document.querySelector('.ph-sheet-body') || document.querySelector('.cal-drawer-body')).scrollTop);
  if (!touch) { await page.mouse.move(vp.width - 200, vp.height / 2 + 100); await page.mouse.wheel(0, dy); await settle(page, from); }
  else {
    const cdp = await page.context().newCDPSession(page), down = dy > 0;
    for (let done = 0; done < Math.abs(dy); done += 380) {
      const before = await page.evaluate(() => (document.querySelector('.ph-sheet-body') || document.querySelector('.cal-drawer-body')).scrollTop);
      let y = down ? 640 : 230;
      await cdp.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: [{ x: 330, y }] });
      for (let i = 0; i < 19; i++) { y += down ? -20 : 20; await cdp.send('Input.dispatchTouchEvent', { type: 'touchMove', touchPoints: [{ x: 330, y }] }); await frame(page); }
      await cdp.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] });
      await settle(page, before);
    }
    await cdp.detach();
  }
}

(async () => {
  const browser = await chromium.launch(process.env.PW_CHROMIUM ? { executablePath: process.env.PW_CHROMIUM } : {});
  const cases = [['desktop 1920x990', 1920, 990, false], ['desktop 1280x720', 1280, 720, false], ['PWA 1280x800', 1280, 800, false], ['phone 390x844', 390, 844, true]];
  for (const [label, width, height, touch] of cases) {
    const vp = { width, height };
    const { page, errors } = await newPage(browser, vp, touch);
    await page.goto(`${BASE}/calendar?date=${day}`);
    const chip = page.locator('text=ALPHIN CUTI').first();
    await chip.waitFor({ timeout: 60000 });
    if (touch) { // the phone's welcome sheet may or may not be up yet; wait for it only briefly
      await page.locator('.m-onboarding header button', { hasText: 'Skip' }).click({ timeout: 6000 }).catch(() => {});
      await page.locator('.m-onboarding').waitFor({ state: 'detached', timeout: 5000 }).catch(() => {});
    }
    await chip.click();
    await page.locator('.cal-mdetail .rsvp').waitFor({ timeout: 20000 });
    // the drawer's / bottom sheet's slide-in (every finite animation) is over and the 14 people are listed
    await page.waitForFunction(() => document.querySelectorAll('.cal-mdetail .prow').length === 14
      && document.getAnimations().every(a => a.effect.getTiming().iterations === Infinity || a.playState !== 'running'));

    const g0 = await page.evaluate(geo);
    assert.equal(g0.rows, 14, `${label}: 14 invited people listed`);
    assert.ok(g0.sh > g0.ch + 100, `${label}: the detail is taller than the drawer (${g0.sh} > ${g0.ch})`);
    assert.ok(inside(g0.rsvp, g0), `${label}: Going / Maybe / Can't go in view at the top`);
    assert.ok(inside(g0.chat, g0) && g0.chat.bottom <= g0.drawer.bottom + 0.5, `${label}: Open in Chat inside the drawer at the top`);
    if (SHOT) await page.screenshot({ path: `${SHOT}/${label.replace(/\W+/g, '-')}-top.png` });

    await scrollBy(page, touch, vp, 250);
    const g1 = await page.evaluate(geo);
    assert.ok(g1.st > g0.st + 50, `${label}: scrollTop grows after the wheel / finger drag (${g0.st} -> ${g1.st})`);

    await scrollBy(page, touch, vp, 4000);
    const g2 = await page.evaluate(geo);
    assert.ok(g2.st >= g2.sh - g2.ch - 2, `${label}: reaches the very bottom (${g2.st} of ${g2.sh - g2.ch})`);
    assert.ok(inside(g2.last, g2), `${label}: row 14 fully visible (${JSON.stringify(g2.last)} in ${g2.top}-${g2.bottom})`);
    assert.ok(g2.last.bottom <= g2.foot.top + 0.5, `${label}: row 14 sits above the footer`);
    assert.ok(inside(g2.rsvp, g2), `${label}: the RSVP header stays in view while scrolled`);
    assert.ok(inside(g2.chat, g2) && g2.chat.left >= g2.drawer.left && g2.chat.right <= g2.drawer.right && g2.chat.bottom <= g2.drawer.bottom + 0.5, `${label}: Open in Chat stays inside the drawer`);
    assert.ok(g2.docSH <= height + 1, `${label}: the page itself did not scroll (${g2.docSH})`);
    if (SHOT) await page.screenshot({ path: `${SHOT}/${label.replace(/\W+/g, '-')}-bottom.png` });

    await scrollBy(page, touch, vp, -4000);
    assert.ok((await page.evaluate(geo)).st <= 2, `${label}: scrolls back to the top`);
    assert.deepEqual(errors, [], `${label}: no page errors`);
    await page.context().close();
    console.log(`ok - ${label}`);
  }
  await browser.close();
})().catch(e => { console.error(e); process.exit(1); });
