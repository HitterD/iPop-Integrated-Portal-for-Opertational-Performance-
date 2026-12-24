// Global search v2 (item 205) with REAL input in Chromium: keyboard (Ctrl+K, typing, arrows, Tab / Shift+Tab, Enter), mouse clicks and
// phone taps, light and dark. The search API is the real one (tests/IPop.SearchApiHost: real endpoints and providers over a seeded SQLite,
// including GET /api/search/frequent-contacts); everything else is stubbed in the browser and nothing real is touched.
// Checks: the start screen (Quick actions, Frequently contacted, recent searches, one keyboard line), chips only for modules with results,
// Tab moving between chips, the preview of the active row (person facts, no NIK/position for an ordinary user, an "Admin only" block for an
// admin, mail detail read once for the settled row), skeleton rows while a module is still searching, the no-results screen, the preview
// column gone under 900 px, and the phone screen (3x2 tiles, swipeable contacts, numbered chips that do not overlap, tap to open).
// Serve first:  dotnet run --project src/IPop.WebHost --urls http://127.0.0.1:5173   and   dotnet run --project tests/IPop.SearchApiHost -- http://127.0.0.1:5290
// Run: BASE=http://127.0.0.1:5173 SEARCH_API=http://127.0.0.1:5290 node tests/global-search.browser.cjs   (OUT=<dir> saves screenshots)
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');

const BASE = process.env.BASE || 'http://127.0.0.1:5173';
const SEARCH_API = process.env.SEARCH_API;
const OUT = process.env.OUT;
if (!SEARCH_API) { console.error('SEARCH_API is not set (start tests/IPop.SearchApiHost and pass its URL)'); process.exit(2); }
if (OUT) fs.mkdirSync(OUT, { recursive: true });

const ME = { nik: 'ME-1', name: 'Demo User', position: null, department: 'ICT', departmentCode: 'ICT', site: 'HQ', siteCode: 'HQ',
  manager: null, email: 'me@ipop.co.id', extension: null, location: null, status: 'online', roles: [] };
const HISTORY = [['budget 2027', 1], ['ratna', 2], ['safety induction', 3], ['po 4410', 4], ['ICT capex', 5], ['old one', 6]]
  .map(([q, h]) => ({ id: `00000000-0000-0000-0000-00000000000${h}`, query: q, searchedAt: new Date(Date.now() - h * 3600e3).toISOString() }));

async function newPage(browser, { width, height, phone = false, theme = 'light', admin = false, slowMail = 0 }) {
  const ctx = await browser.newContext({ viewport: { width, height }, ...(phone ? { isMobile: true, hasTouch: true, deviceScaleFactor: 2 } : {}) });
  await ctx.addInitScript(t => { try { localStorage.setItem('ipop-theme', t); localStorage.setItem('ipop.refresh', 'r'); } catch {} }, theme);
  const page = await ctx.newPage();
  const errors = [], mailReads = [], searches = [], calendarReads = [];
  page.on('pageerror', e => errors.push(e.message));
  await page.route('**/api/**', async r => {
    const u = new URL(r.request().url()), p = u.pathname;
    const json = body => r.fulfill({ contentType: 'application/json', body: JSON.stringify(body) });
    if (p === '/api/auth/refresh') return json({ accessToken: 'x.y.z', refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: false });
    if (p === '/api/directory/me') return json({ ...ME, roles: admin ? ['Admin'] : [] });
    if (p === '/api/me/permissions') return json([]);
    if (p === '/api/search/history') return json(r.request().method() === 'GET' ? HISTORY : {});
    if (p.startsWith('/api/search/')) {
      const m = p.match(/^\/api\/search\/modules\/(\w+)$/);
      if (m) searches.push(m[1]);
      if (m && m[1] === 'mail' && slowMail) await new Promise(res => setTimeout(res, slowMail));
      try {
        const resp = await r.fetch({ url: SEARCH_API + p + u.search, headers: admin ? { ...r.request().headers(), 'X-Test-Admin': '1' } : r.request().headers() });
        return await r.fulfill({ response: resp });
      } catch { return; }   // the page closed while this request was in flight
    }
    const cal = p.match(/^\/api\/calendar\/person\/([^/]+)$/);
    if (cal) calendarReads.push(decodeURIComponent(cal[1]));
    const mail = p.match(/^\/api\/mail\/([0-9a-f-]{36})$/);
    if (mail) {
      mailReads.push(mail[1]);
      return json({ id: mail[1], senderId: mail[1], senderName: 'Hendra Wijaya', senderNik: '', subject: 'Ratna Wulandari', body: 'Hi all,\nPlease find the final budget attached for Ratna.', isHtml: false,
        signature: null, sentAt: new Date().toISOString(), inReplyToId: null, threadRootId: null, threadCount: 1, isStarred: false, isRead: true, folder: 'inbox',
        pdfExportRequestedBy: null, pdfExportRequestedAt: null, recipients: [{ userId: mail[1], name: 'Finance Team', nik: '', email: 'f@ipop.co.id', recipientType: 'to' }],
        attachments: [{ id: mail[1], fileName: 'Budget_2027_ICT.xlsx', fileSize: 86016, mimeType: 'application/xlsx', thumbnailUrl: null }], deliveryState: [] });
    }
    return r.fulfill({ status: 404, contentType: 'application/json', body: '{}' });
  });
  return { ctx, page, errors, mailReads, searches, calendarReads };
}

const shot = (page, name) => OUT ? page.screenshot({ path: `${OUT}/${name}.png` }) : null;
const text = async (page, sel) => ((await page.locator(sel).first().textContent()) ?? '').replace(/\s+/g, ' ').trim();
// A chip's label: its own text nodes (Blazor puts comment markers first; the count is a child span).
const chips = page => page.$$eval('.cp-chip', cs => cs.map(c => [...c.childNodes].filter(n => n.nodeType === 3).map(n => n.textContent).join('').trim()));
const onIs = (page, name) => page.waitForFunction(n => { const c = document.querySelector('.cp-chip.on'); return c && [...c.childNodes].filter(x => x.nodeType === 3).map(x => x.textContent).join('').trim() === n; }, name, { timeout: 10000 });

async function open(page) {
  await page.goto(`${BASE}/dashboard`);
  await page.waitForSelector('.shell, .sidebar, nav', { timeout: 90000 });
  await page.waitForTimeout(1500);
  await page.keyboard.press('Control+k');
}

(async () => {
  const browser = await chromium.launch(process.env.CHROME ? { executablePath: process.env.CHROME } : {});
  try {
    for (const theme of ['light', 'dark']) {
      const { page, errors, mailReads, calendarReads } = await newPage(browser, { width: 1280, height: 800, theme });
      await open(page);
      await page.waitForSelector('.cp-card.gs-wide .gs-qa-row', { timeout: 20000 });
      // A · before typing
      assert.deepEqual(await page.$$eval('.gs-qa-row', b => b.map(x => x.textContent.trim())), ['New mail', 'New event', 'New note', 'New chat', 'Start a call', 'New ticket']);
      await page.waitForFunction(() => document.querySelectorAll('.gs-ppl button').length === 3, null, { timeout: 10000 });
      assert.deepEqual(await page.$$eval('.gs-ppl .gs-ppl-n', s => s.map(x => x.textContent.trim())), ['Eka', 'Budi', 'Ratna'], 'calls and chats of the last 30 days, then recent DMs');
      assert.equal(await page.locator('.gs-hist').count(), 5, 'at most 5 recent searches');
      assert.equal(await page.locator('.cp-hint').count(), 0, 'no ESC pill');
      assert.match(await text(page, '.gs-foot'), /^↑↓ ?Navigate ?↵ ?Open ?Esc ?Close$/, 'one keyboard line, no Filter before typing');
      await page.waitForTimeout(400);   // after the open animation (scale .97 to 1)
      const card = await page.locator('.cp-card').boundingBox();
      assert.ok(Math.abs(card.width - 800) <= 1, `palette is 800 px wide: ${card.width}`);
      await shot(page, `desk-empty-${theme}`);
      await page.keyboard.press('ArrowDown');
      await page.keyboard.press('ArrowDown');
      assert.equal(await text(page, '.gs-hist.active .n'), 'ratna');
      await page.keyboard.press('Enter');   // runs the recent search "ratna"
      // B/C · typing: chips only for modules with results, People list kept, preview of the active row
      await page.waitForFunction(() => document.querySelectorAll('.ppl .cp-row').length >= 20, null, { timeout: 20000 });
      await page.waitForFunction(() => !document.querySelector('.cp-chip-dot'), null, { timeout: 10000 });
      assert.deepEqual(await chips(page), ['All', 'People', 'Chat', 'Mail'], 'Notes, Calendar, Calls, Tickets found nothing: no chip');
      assert.match(await text(page, '.gs-foot'), /Tab ?Filter/);
      const firstName = await text(page, '.ppl .cp-row .n');
      assert.ok(firstName.startsWith(await text(page, '.gs-pv-p .gs-pv-t')), 'the preview shows the active row (the row also carries the twin email)');
      assert.match(await text(page, '.gs-pv-p .gs-dl'), /Email ?.+@ipop\.co\.id ?Department ?Finance ?Division ?Accounting/);
      assert.equal(await page.locator('.gs-adm').count(), 0, 'no Admin only block for an ordinary user');
      assert.equal(await page.locator('.gs-nik').count(), 0, 'no NIK in the rows for an ordinary user');
      assert.ok(!/19-0\d{3}|Asst\. Manager/.test(await page.locator('.cp-card').textContent()), 'neither NIK nor position anywhere');
      assert.deepEqual(await page.$$eval('.gs-pv-p .gs-btn', b => b.map(x => x.textContent.trim())), ['Chat', 'Call', 'Calendar', 'Invite']);
      await page.keyboard.press('ArrowDown'); await page.keyboard.press('ArrowDown');
      await page.waitForTimeout(250);
      assert.ok((await text(page, '.ppl .cp-row.active .n')).startsWith(await text(page, '.gs-pv-p .gs-pv-t')), 'the preview follows the arrows');
      assert.notEqual(await text(page, '.gs-pv-p .gs-pv-t'), 'Ratna Dewi', 'moved past the two Ratna Dewi rows');
      await shot(page, `desk-people-${theme}`);
      // Tab / Shift+Tab move between chips (Enter is no longer redirected to the calendar)
      await page.keyboard.press('Tab');
      await onIs(page, 'People');
      await page.keyboard.press('Tab');
      await onIs(page, 'Chat');
      assert.deepEqual(await chips(page), ['All', 'People', 'Chat', 'Mail'], 'the other chips stay under a filter');
      await page.keyboard.press('Shift+Tab');
      await onIs(page, 'People');
      assert.ok(await page.evaluate(() => document.activeElement?.matches('.cp-card input')), 'focus stays in the search box');
      // Mail: real click on the chip; the detail is read once for the row that stays active
      await page.locator('.cp-chip', { hasText: 'Mail' }).click();
      await page.waitForSelector('.gs-pv .gs-pv-body', { timeout: 10000 });
      assert.match(await text(page, '.gs-pv .gs-pv-body'), /Please find the final budget/);
      assert.match(await text(page, '.gs-pv-att'), /Budget_2027_ICT\.xlsx/);
      assert.equal(mailReads.length, 1, `one read for the active mail: ${mailReads}`);
      await page.locator('.cp-card input').focus();
      await page.keyboard.press('ArrowDown'); await page.keyboard.press('ArrowUp'); await page.keyboard.press('ArrowDown');
      await page.waitForTimeout(600);
      assert.equal(mailReads.length, 2, `arrowing through fetches only the row that settles: ${mailReads}`);
      await shot(page, `desk-mail-${theme}`);
      // Preview action: Calendar opens the person's calendar (by user id, never a NIK)
      await page.locator('.cp-chip', { hasText: 'People' }).click();
      await page.waitForSelector('.gs-pv-p');
      assert.deepEqual(errors, [], 'no page errors');
      await page.locator('.gs-pv-p .gs-btn', { hasText: 'Calendar' }).click();
      // The calendar page asks for that person by user id (the stub answers 404, so the page then falls back to /calendar).
      await page.waitForFunction(() => location.pathname.startsWith('/calendar'), null, { timeout: 10000 });
      for (let i = 0; i < 50 && !calendarReads.length; i++) await page.waitForTimeout(100);
      assert.ok(calendarReads.length && calendarReads.every(k => /^[0-9a-f-]{36}$/.test(k)), `calendar opened by user id, never a NIK: ${calendarReads}`);
      await page.waitForFunction(() => !document.querySelector('.cp-card'), null, { timeout: 5000 });
      await page.unrouteAll({ behavior: 'ignoreErrors' }); await page.context().close();
    }
    // Admin: NIK next to the name, position in front of Department · Division, an Admin only block; loading skeleton; no results; < 900 px
    {
      const { page, errors } = await newPage(browser, { width: 1280, height: 800, admin: true, slowMail: 6000 });
      await open(page);
      await page.waitForSelector('.cp-card input');
      await page.keyboard.type('ratna', { delay: 30 });
      await page.waitForFunction(() => document.querySelectorAll('.ppl .cp-row').length >= 20, null, { timeout: 20000 });
      // Only Mail is held back (slowMail); every other module is answered by the real search API, which on a loaded runner can
      // still be busy when People has filled (Build and deploy on 96b1e32 saw 4 skeleton rows: Mail plus one more module).
      // Wait until Mail is the one module still searching, then check its skeleton. Mail is held 6 s so that window stays open.
      await page.waitForFunction(() => {
        const busy = [...document.querySelectorAll('.cp-group-h')].filter(h => /Searching/.test(h.querySelector('.cp-group-s')?.textContent || ''));
        return busy.length === 1 && /Mail/.test(busy[0].firstElementChild?.textContent || '');
      }, null, { timeout: 4000, polling: 20 }).catch(async () => {
        const busy = await page.locator('.cp-group-h', { hasText: 'Searching' }).allTextContents();
        throw new Error(`only Mail should still be searching once People has filled, still searching: ${JSON.stringify(busy)}`);
      });
      assert.equal(await page.locator('.gs-skrow').count(), 2, 'two skeleton rows for Mail, still searching');
      assert.equal(await page.locator('.cp-chip', { hasText: 'Mail' }).locator('.cp-chip-dot').count(), 1, 'the Mail chip has a dot');
      await shot(page, 'desk-loading-light');
      await page.waitForFunction(() => !document.querySelector('.gs-skrow'), null, { timeout: 10000 });
      for (let i = 0; i < 2; i++) await page.keyboard.press('ArrowDown');
      await page.waitForFunction(() => document.querySelector('.gs-pv-p .gs-pv-t')?.textContent.trim() === 'Ratna Wulandari');
      assert.match(await text(page, '.ppl .cp-row.active'), /Ratna Wulandari\s*19-0100/);
      assert.match(await text(page, '.ppl .cp-row.active .s'), /^Asst\. Manager 1 · ICT · IT Infrastructure/);
      assert.match(await text(page, '.gs-adm'), /Admin only ?Position ?Asst\. Manager 1 ?NIK ?19-0100/);
      await shot(page, 'desk-admin-light');
      await page.locator('.cp-card input').fill('');
      await page.keyboard.type('zzzz', { delay: 30 });
      await page.waitForSelector('.gs-none', { timeout: 15000 });
      assert.equal(await page.locator('.cp-chips').count(), 0, 'no chips without results');
      assert.equal(await page.locator('.gs-hist').count(), 3, '3 recent searches');
      assert.equal(await page.locator('.gs-qa-row').count(), 6);
      await shot(page, 'desk-nores-light');
      await page.setViewportSize({ width: 860, height: 800 });
      await page.locator('.cp-card input').fill('');
      await page.keyboard.type('ratna', { delay: 30 });
      await page.waitForSelector('.ppl .cp-row', { timeout: 15000 });
      assert.equal(await page.locator('.gs-pv-p').evaluate(e => getComputedStyle(e).display), 'none', 'no preview column under 900 px');
      assert.deepEqual(errors, [], 'no page errors (admin)');
      await page.unrouteAll({ behavior: 'ignoreErrors' }); await page.context().close();
    }
    // Item 734 · Escape layering with real keys. The closed palette holds no layer (it used to swallow the first Escape after load), and
    // over a dialog one Escape closes the palette only. The second round covers the other keydown listener order (Blazor's is now first).
    {
      const { page, errors } = await newPage(browser, { width: 1280, height: 800 });
      await page.goto(`${BASE}/dashboard`);
      await page.waitForSelector('.me-card', { timeout: 90000 });
      await page.waitForTimeout(1500);
      await page.click('.me-card');
      await page.waitForSelector('.me-menu');
      await page.keyboard.press('Escape');
      await page.waitForSelector('.me-menu', { state: 'detached', timeout: 3000 });   // the very first Escape after load
      await page.click('.me-card');
      await page.click('.me-menu button:has-text("Edit profile")');
      await page.waitForSelector('.acct-sheet');
      for (const round of [1, 2]) {
        await page.keyboard.press('Control+k');
        await page.waitForFunction(() => document.activeElement?.matches('.cp-card input'), null, { timeout: 10000 });
        await page.keyboard.press('Escape');
        await page.waitForSelector('.cp-card', { state: 'detached', timeout: 3000 });
        await page.waitForTimeout(300);
        assert.equal(await page.locator('.acct-sheet').count(), 1, `round ${round}: the dialog under the palette stays open`);
      }
      await page.keyboard.press('Escape');
      await page.waitForSelector('.acct-sheet', { state: 'detached', timeout: 3000 });
      assert.deepEqual(errors, [], 'no page errors (Escape)');
      await page.unrouteAll({ behavior: 'ignoreErrors' }); await page.context().close();
    }
    // Item 734 · phone: the system Back button and Escape each close the search, and the page stays
    {
      const { page, errors } = await newPage(browser, { width: 390, height: 844, phone: true });
      await page.goto(`${BASE}/dashboard`);
      await page.waitForTimeout(3500);
      for (const close of [() => page.goBack(), () => page.keyboard.press('Escape')]) {
        await page.keyboard.press('Control+k');
        await page.waitForSelector('.m-search .gs-mqa button', { timeout: 20000 });
        await page.waitForTimeout(400);
        await close();
        await page.waitForSelector('.m-search', { state: 'detached', timeout: 5000 });
        await page.waitForTimeout(400);
        assert.equal(new URL(page.url()).pathname, '/dashboard');
      }
      assert.deepEqual(errors, [], 'no page errors (phone Back)');
      await page.unrouteAll({ behavior: 'ignoreErrors' }); await page.context().close();
    }
    // Phone 390x844: taps only, no preview
    for (const theme of ['light', 'dark']) {
      const { page, errors } = await newPage(browser, { width: 390, height: 844, phone: true, theme });
      await page.goto(`${BASE}/dashboard`);
      await page.waitForTimeout(3500);
      await page.keyboard.press('Control+k');
      await page.waitForSelector('.m-search .gs-mqa button', { timeout: 20000 });
      assert.equal(await page.locator('.gs-mqa button').count(), 6, '3x2 Quick action tiles');
      const tiles = await page.locator('.gs-mqa button').evaluateAll(b => b.map(x => x.getBoundingClientRect().top));
      assert.equal(new Set(tiles.map(Math.round)).size, 2, 'two rows of tiles');
      await page.waitForSelector('.gs-mppl button');
      assert.equal(await page.locator('.m-search-jumps').count(), 0, 'Jump to is gone');
      await shot(page, `phone-empty-${theme}`);
      await page.tap('.m-search input');
      await page.keyboard.type('ratna', { delay: 40 });
      await page.waitForFunction(() => document.querySelectorAll('.m-search .ppl .m-search-hit').length >= 20, null, { timeout: 20000 });
      await page.waitForFunction(() => !document.querySelector('.m-search .cp-chip-dot'), null, { timeout: 10000 });
      const pc = await page.$$eval('.gs-mchips button', b => b.map(x => ({ t: x.textContent.replace(/\s+/g, ' ').trim(), l: x.getBoundingClientRect().left, r: x.getBoundingClientRect().right, sw: x.scrollWidth, cw: x.clientWidth })));
      assert.deepEqual(pc.map(c => c.t.replace(/(\D)(\d)/, '$1 $2')), ['All 38', 'People 30', 'Chat 6', 'Mail 2'], 'numbered chips, only modules with results');
      for (let i = 1; i < pc.length; i++) assert.ok(pc[i].l >= pc[i - 1].r, `chips do not overlap: ${JSON.stringify(pc)}`);
      assert.ok(pc.every(c => c.sw <= c.cw + 1), 'chips do not shrink below their text');
      assert.equal(await page.locator('.m-search .gs-pv').count(), 0, 'no preview on the phone');
      await shot(page, `phone-typing-${theme}`);
      await page.tap('.gs-mchips button:has-text("Mail")');
      await page.waitForSelector('.m-search h3:has-text("Mail")');
      await page.tap('.gs-mchips button:has-text("All")');
      await page.waitForSelector('.m-search .ppl .gs-mchat');
      assert.deepEqual(errors, [], 'no page errors (phone)');
      await page.tap('.m-search .ppl .gs-mchat');
      await page.waitForFunction(() => location.pathname === '/chat' && /^\?p=p[0-9a-f]+$/.test(location.search), null, { timeout: 10000 });
      await page.waitForFunction(() => !document.querySelector('.m-search'), null, { timeout: 5000 });   // after the 180 ms close animation
      await page.waitForTimeout(800);
      assert.match(page.url(), /\/chat\?p=p[0-9a-f]+/, 'still on the chat (closing the overlay did not go Back)');
      await page.unrouteAll({ behavior: 'ignoreErrors' }); await page.context().close();
    }
    console.log('global-search.browser: ok');
  } finally { await browser.close(); }
})().catch(e => { console.error(e); process.exit(1); });
