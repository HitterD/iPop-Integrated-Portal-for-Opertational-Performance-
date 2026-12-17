// People search with REAL input in Chromium (Blazor app served by IPop.WebHost, API mocked in the browser, nothing real touched):
// Ctrl+K "All" gives People their own scroll box (<= 60% of the window) with a sticky "People · N" header while the other
// modules stay reachable below; 20 rows per request and the next 20 load when the list is scrolled near its end; each row shows
// Department · Division and same-name colleagues in the same unit also show their email (never the NIK, office rule); the same on the phone and in the chat sidebar.
// Serve first: dotnet run --project src/IPop.WebHost --urls http://127.0.0.1:5173   Run: BASE=http://127.0.0.1:5173 node tests/chat-people-search.browser.cjs
// OUT=<dir> saves screenshots. CHROME=<path> uses an installed Chromium. PW_PROJECT=<dir with node_modules/playwright> is optional.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');

const BASE = process.env.BASE || 'http://127.0.0.1:5173';
const OUT = process.env.OUT;
if (OUT) fs.mkdirSync(OUT, { recursive: true });

const ME = { nik: '0001', name: 'Demo User', position: 'Engineer', department: 'ICT', departmentCode: 'ICT', site: 'HQ', siteCode: 'HQ',
  manager: null, email: 'demo@example.test', extension: null, location: null, status: 'online', roles: ['Admin'] };

// 23 people matching "ratna", already in the server's ranking order (the server tests prove the order itself).
const UNITS = [['ICT', 'IT Infrastructure'], ['Finance', 'Accounting'], ['Production', 'Assembly Line 2'], ['HR', 'Recruitment'], ['Finance', 'Tax'], ['Purchasing', 'Local Sourcing']];
const NAMES = ['Ratna Wulandari', 'Ratna Dewi', 'Ratna Dewi', 'Ratnasari Putri', 'Ayu Ratnawati', 'Dewi Ratnasari', 'Dian Ratnasari', 'Bayu Pratnaya',
  'Hendra Karatna', 'Yohana Seratna', 'Andi Suratna', 'Maya Ratnaningsih', 'Tri Ratnawulan', 'Sinta Ratnadewi', 'Fajar Ratnanto', 'Lina Ratnasih',
  'Omar Ratnawan', 'Putu Ratna', 'Rizky Ratnaputra', 'Wulan Ratnasari', 'Zahra Ratnaya', 'Indah Permatasari', 'Yusuf Ratnamurti'];
const PEOPLE = NAMES.map((name, i) => {
  const [dept, div] = i === 2 ? UNITS[1] : UNITS[i % UNITS.length];
  return { id: `p${i}`, nik: `19-${String(100 + i).padStart(4, '0')}`, name, dept: i === 1 ? 'Finance' : dept, div: i === 1 ? 'Accounting' : div };
});
// Ratna Dewi x2 share Finance · Accounting, so only they carry the tiebreaker.
const twin = (p) => p.name === 'Ratna Dewi';
const GUID = (id) => `00000000-0000-0000-0000-${id.slice(1).padStart(12, '0')}`;
const initials = (n) => n.split(' ').map(w => w[0]).slice(0, 2).join('');
const hit = (p) => ({ id: p.id, module: 'people', title: p.name, subtitle: `${p.dept} · ${p.div}`, snippet: null, url: `/directory/person/${p.id}`, icon: 'user',
  updatedAt: '2026-12-01T00:00:00Z', match: 'contains', avatarColor: '#4a6fa5', initials: initials(p.name), nik: GUID(p.id),   // a non-admin gets the user id as link key, never the NIK
   status: 'free', mark: twin(p) ? `${p.name.toLowerCase().replace(' ', '.')}.${p.id}@ipop.co.id` : null });
const CHAT = Array.from({ length: 6 }, (_, i) => ({ id: `c${i}`, module: 'chat', title: i === 0 ? 'Ratna Wulandari' : `QA Daily ${i}`, subtitle: 'Direct message', snippet: null, url: '/chat', icon: 'message-circle', updatedAt: null, match: 'contains' }));
const MAIL = Array.from({ length: 2 }, (_, i) => ({ id: `m${i}`, module: 'mail', title: `Laporan ${i}`, subtitle: 'ratna@ipop.co.id', snippet: null, url: '/mail', icon: 'mail', updatedAt: null, match: 'contains' }));
const MODULES = [{ key: 'people', label: 'People', icon: 'users', order: 1 }, { key: 'chat', label: 'Chat', icon: 'message-circle', order: 2 }, { key: 'mail', label: 'Mail', icon: 'mail', order: 3 }];

async function newPage(browser, { width, height, phone = false, theme = 'light' }) {
  const ctx = await browser.newContext({ viewport: { width, height }, ...(phone ? { isMobile: true, hasTouch: true, deviceScaleFactor: 2 } : {}) });
  await ctx.addInitScript(t => { try { localStorage.setItem('ipop-theme', t); localStorage.setItem('ipop.refresh', 'r'); } catch {} }, theme);
  // Counts the IntersectionObservers that watch a People list's end marker (.ppl-end) and are still connected: a page that
  // loads must not leave the previous page's observer behind.
  await ctx.addInitScript(() => {
    window.__pplObservers = new Set();
    const Native = window.IntersectionObserver;
    window.IntersectionObserver = class extends Native {
      observe(el) { if (el && el.classList && el.classList.contains('ppl-end')) window.__pplObservers.add(this); return super.observe(el); }
      disconnect() { window.__pplObservers.delete(this); return super.disconnect(); }
    };
  });
  const page = await ctx.newPage();
  const errors = [], reqs = [], unmocked = [], dms = [];
  page.on('pageerror', e => errors.push(e.message));
  await page.route('**/api/**', r => {
    const u = new URL(r.request().url()), p = u.pathname, q = u.searchParams;
    const json = body => r.fulfill({ contentType: 'application/json', body: JSON.stringify(body) });
    if (p === '/api/auth/refresh') return json({ accessToken: 'x.y.z', refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: false });
    if (p === '/api/directory/me') return json(ME);
    if (p === '/api/me/permissions') return json(['hub.use']);
    if (p === '/api/search/modules') return json(MODULES);
    if (p === '/api/search/history') return json([]);
    const m = p.match(/^\/api\/search\/modules\/(\w+)$/);
    if (m) {
      const page_ = +q.get('page') || 1, size = +q.get('pageSize') || 5, key = m[1];
      reqs.push(`${key}:${page_}:${size}`);
      const all = key === 'people' ? PEOPLE.map(hit) : key === 'chat' ? CHAT : MAIL;
      const items = all.slice((page_ - 1) * size, page_ * size);
      return json({ module: key, status: 'ready', items, total: all.length, page: page_, pageSize: size, hasMore: page_ * size < all.length });
    }
    if (p === '/api/chat/people') {                      // the chat sidebar: 22 people (Ratna Wulandari already has a DM and is left out)
      const page_ = +q.get('page') || 1, size = +q.get('pageSize') || 20, all = PEOPLE.slice(1);
      reqs.push(`chatpeople:${page_}:${size}`);
      const items = all.slice((page_ - 1) * size, page_ * size).map(x => ({ id: GUID(x.id), nik: null, photoId: null, avatarColor: '#4f6d8f', name: x.name, email: `${x.id}@ipop.co.id`, department: x.dept, division: x.div,
        mark: twin(x) ? `${x.name.toLowerCase().replace(' ', '.')}.${x.id}@ipop.co.id` : null, presenceStatus: 'off' }));
      return json({ items, total: all.length, page: page_, pageSize: size, hasMore: page_ * size < all.length });
    }
    if (p === '/api/chat/rooms' || p === '/api/chat/rooms/search' || p === '/api/chat/rooms/archived') {
      const dm = { id: '11111111-1111-1111-1111-111111111111', type: 'dm', name: null, recipientNik: PEOPLE[0].nik, recipientName: 'Ratna Wulandari', lastMessage: 'Siap, nanti saya kirim filenya',
        lastMessageAt: new Date().toISOString(), unreadCount: 0, isMuted: false, isArchived: false, isPinned: false, presenceStatus: 'on', hasDraft: false, hasUnreadMention: false, muteExpiresAt: null, readReceiptsEnabled: true };
      const items = p === '/api/chat/rooms/archived' || q.get('tab') === 'groups' ? [] : [dm];
      return json({ items, totalCount: items.length, page: 1, pageSize: 50 });
    }
    if (p === '/api/chat/rooms/dm' && r.request().method() === 'POST') {   // "Chat now": the DM is opened by user id (no NIK exists client-side)
      dms.push(r.request().postDataJSON());
      return r.fulfill({ status: 400, contentType: 'application/json', body: '{}' });
    }
    unmocked.push(p);
    return r.fulfill({ status: 404, contentType: 'application/json', body: '{}' });
  });
  return { ctx, page, errors, reqs, unmocked, dms };
}

const shot = (page, name) => OUT ? page.screenshot({ path: `${OUT}/${name}.png` }) : null;
/** Frame times (rAF deltas) while `scroll` runs: the lists must scroll smoothly (content-visibility rows, solid sticky header, no blur). */
async function frames(page, scroll) {
  await page.evaluate(() => { window.__f = []; let last = performance.now(); const tick = t => { window.__f.push(t - last); last = t; if (!window.__fstop) requestAnimationFrame(tick); }; window.__fstop = false; requestAnimationFrame(tick); });
  await scroll();
  const f = await page.evaluate(() => { window.__fstop = true; return window.__f; });
  f.sort((a, b) => a - b);
  const r = { n: f.length, p50: f[Math.floor(f.length * .5)], p95: f[Math.floor(f.length * .95)], max: f[f.length - 1] };
  if (process.env.FRAMES) console.log('frames', JSON.stringify(r));
  return r;
}
// Frame times depend on the machine (CI renders in software), so the budget is opt-in: FRAME_BUDGET_MS=20 on a real PC.
const budget = (fr, what) => { const b = +process.env.FRAME_BUDGET_MS; if (b) assert.ok(fr.p95 <= b, `${what} stays smooth (p95 frame ${fr.p95.toFixed(1)} ms > ${b})`); };
const text = (page, sel) => page.locator(sel).first().innerText();

async function openPalette(page, theme) {
  await page.goto(`${BASE}/dashboard`);
  await page.waitForSelector('.shell, .sidebar, nav', { timeout: 90000 });
  await page.waitForTimeout(1500);
  await page.keyboard.press('Control+k');
  await page.waitForSelector('.cp-card input', { timeout: 20000 });
  // What a screen reader is told: every insertion of the People live region and every change of its text.
  await page.evaluate(() => {
    window.__live = [];
    const live = n => n.nodeType === 1 && n.matches?.('.ppl-head [aria-live]') ? n : n.querySelector?.('.ppl-head [aria-live]');
    new MutationObserver(ms => {
      for (const m of ms) {
        for (const n of m.addedNodes) { const el = n.nodeType === 1 ? live(n) : null; if (el) window.__live.push('added:' + el.textContent); }
        const t = m.target.nodeType === 3 ? m.target.parentElement : m.target;
        if (t?.matches?.('.ppl-head [aria-live]') && t.textContent) window.__live.push(t.textContent);
      }
    }).observe(document.body, { subtree: true, childList: true, characterData: true });
  });
  await page.keyboard.type('ratna', { delay: 40 });
  await page.waitForSelector('.ppl-head', { timeout: 20000 });
  await page.waitForFunction(() => document.querySelectorAll('.ppl .cp-row').length >= 20, null, { timeout: 20000 });
}

(async () => {
  const browser = await chromium.launch(process.env.CHROME ? { executablePath: process.env.CHROME } : {});
  try {
    for (const theme of ['light', 'dark']) {
      // ── Desktop Ctrl+K ──
      const { page, errors, reqs } = await newPage(browser, { width: 1440, height: 900, theme });
      await openPalette(page, theme);
      assert.equal((await text(page, '.ppl-head')).replace(/\s+/g, ' ').trim().toUpperCase(), 'PEOPLE · 23', 'header carries the server total');
      assert.equal(await page.locator('.ppl .cp-row').count(), 20, 'first page = 20 rows, not 5 and not all 23');
      assert.ok(reqs.includes('people:1:20'), `People asked for 20 per page: ${reqs}`);
      await page.waitForFunction(() => window.__pplObservers.size === 1, null, { timeout: 5000 });   // one observer watches the first page
      const box = await page.locator('.ppl-bounded').boundingBox();
      assert.ok(box.height <= 900 * 0.6 + 1, `People box is at most 60% of the window: ${box.height}`);
      const sc = await page.locator('.ppl-bounded').evaluate(e => ({ sh: e.scrollHeight, ch: e.clientHeight, oy: getComputedStyle(e).overflowY }));
      assert.ok(sc.sh > sc.ch && /auto|scroll/.test(sc.oy), `People scrolls inside its own box: ${JSON.stringify(sc)}`);
      assert.match(await text(page, '.ppl .cp-row .s'), /^ICT · IT Infrastructure/, 'row shows Department · Division');
      const twins = await page.$$eval('.ppl .cp-row', rows => rows.filter(r => r.querySelector('.n')?.textContent.startsWith('Ratna Dewi')).map(r => !!r.querySelector('.ppl-mark')));
      assert.deepEqual(twins, [true, true], 'same name + same unit: both rows show the tiebreaker (email)');
      assert.equal(await page.locator('.ppl .cp-row .ppl-mark').count(), 2, 'no other row shows a tiebreaker');
      await page.waitForTimeout(600);   // the rows' entrance animation is over
      await shot(page, `ctrlk-${theme}-1-top`);
      // Real arrow keys: the active row is scrolled into view below the sticky header, never hidden behind it.
      for (let i = 0; i < 19; i++) await page.keyboard.press('ArrowDown');
      await page.waitForTimeout(150);
      const act = await page.locator('.ppl .cp-row.active').boundingBox();
      const hd = await page.locator('.ppl-head').boundingBox();
      assert.ok(act.y >= hd.y + hd.height - 1 && act.y + act.height <= box.y + box.height + 1, `active row (${act.y}) is inside the box and below the sticky header (${hd.y + hd.height})`);
      assert.equal(await page.locator('.cp-sel').evaluate(e => getComputedStyle(e).display), 'none', 'the gliding bar steps aside for People rows');
      // ArrowUp: the row that becomes active must never sit under the sticky "People · N" header.
      for (let i = 0; i < 19; i++) {
        await page.keyboard.press('ArrowUp');
        await page.waitForTimeout(70);
        const a = await page.locator('.ppl .cp-row.active').boundingBox(), h = await page.locator('.ppl-head').boundingBox();
        assert.ok(a.y >= h.y + h.height - 1, `ArrowUp #${i + 1}: active row (${a.y}) is below the sticky header (${h.y + h.height})`);
      }
      // Real wheel over the People box: sticky header stays put, page 2 loads once near the end.
      await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
      const fr = await frames(page, async () => { for (let i = 0; i < 4; i++) { await page.mouse.wheel(0, 260); await page.waitForTimeout(80); } });
      budget(fr, 'Ctrl+K People scroll');
      const headTop = await page.locator('.ppl-head').evaluate(e => e.getBoundingClientRect().top);
      near(headTop, box.y, 2, 'sticky header stays at the top of the People box');
      await page.waitForFunction(() => document.querySelectorAll('.ppl .cp-row').length === 23, null, { timeout: 15000 });
      assert.equal(reqs.filter(r => r.startsWith('people:2')).length, 1, `page 2 requested exactly once: ${reqs}`);
      assert.ok(reqs.includes('people:2:20'));
      assert.equal(await page.evaluate(() => window.__pplObservers.size), 0, 'no observer left behind once the last page is in');
      // A11y: the count is a polite live region, and the sidebar-style list is not announced as loose items.
      assert.equal(await page.locator('.ppl-head [aria-live="polite"]').count(), 1, 'People · N is a polite live region');
      // ... that is in the DOM (empty) before its text appears, and only ever says the final total (never "People · 0" while loading).
      const heard = await page.evaluate(() => window.__live);
      assert.equal(heard.some(x => x === 'People · 0'), false, `the 0 while loading is never announced: ${JSON.stringify(heard)}`);
      assert.deepEqual(heard.filter((x, i) => i === 0 || x !== heard[i - 1]).filter(x => x !== 'added:'), ['People · 23'], `announced once: ${JSON.stringify(heard)}`);
      assert.equal(heard[0], 'added:', `the live region was inserted empty first: ${JSON.stringify(heard)}`);
      await page.waitForFunction(() => !document.querySelector('.ppl-loading'), null, { timeout: 5000 });
      assert.equal(await page.locator('.ppl-end').count(), 0, 'no more pages: sentinel gone');
      await shot(page, `ctrlk-${theme}-2-scrolled`);
      // Other modules are still reachable below People (page scroll of the results box).
      await page.mouse.move(box.x + box.width / 2, box.y + box.height + 40);
      await page.mouse.wheel(0, 600);
      await page.waitForTimeout(150);
      const chatGroup = await page.locator('.cp-group', { hasText: 'Chat' }).first().boundingBox();
      const card = await page.locator('.cp-card').boundingBox();
      assert.ok(chatGroup && chatGroup.y < card.y + card.height, 'the Chat group is reachable below People');
      await shot(page, `ctrlk-${theme}-3-modules`);
      // The People chip: the palette's own box scrolls, same rule for the keys.
      await page.locator('.cp-chip', { hasText: 'People' }).click();
      await page.waitForSelector('.ppl:not(.ppl-bounded) .cp-row');
      await page.waitForTimeout(500);
      for (let i = 0; i < 14; i++) await page.keyboard.press('ArrowDown');
      for (let i = 0; i < 14; i++) {
        await page.keyboard.press('ArrowUp');
        await page.waitForTimeout(70);
        const a = await page.locator('.ppl .cp-row.active').boundingBox(), h = await page.locator('.ppl-head').boundingBox();
        assert.ok(a.y >= h.y + h.height - 1, `People chip, ArrowUp #${i + 1}: active row (${a.y}) is below the sticky header (${h.y + h.height})`);
      }
      assert.deepEqual(errors, [], 'no page errors');
      await page.context().close();
    }
    // ── Phone: same rules, finger scroll (real touch gestures through CDP) ──
    {
      const { page, errors, reqs } = await newPage(browser, { width: 390, height: 844, phone: true });
      await page.goto(`${BASE}/dashboard`);
      await page.waitForTimeout(3500);
      await page.keyboard.press('Control+k');
      await page.waitForSelector('.m-search input', { timeout: 20000 });
      await page.keyboard.type('ratna', { delay: 40 });
      await page.waitForSelector('.m-search .ppl-head', { timeout: 20000 });
      await page.waitForFunction(() => document.querySelectorAll('.m-search .ppl .m-search-hit').length >= 20, null, { timeout: 20000 });
      assert.equal((await text(page, '.m-search .ppl-head')).replace(/\s+/g, ' ').trim().toUpperCase(), 'PEOPLE · 23');
      assert.equal(await page.locator('.m-search .ppl .m-search-hit').count(), 20, 'phone: 20 rows first');
      assert.match(await text(page, '.m-search .ppl .m-search-hit small'), /^ICT · IT Infrastructure/, 'phone row shows Department · Division');
      assert.ok(reqs.includes('people:1:20'), `phone People asked for 20 per page: ${reqs}`);
      await page.waitForTimeout(400);
      await shot(page, 'phone-1-top');
      const cdp = await page.context().newCDPSession(page);
      // A finger drag from (x, y) upwards by dy px: touchStart, many touchMoves, touchEnd (browser-level input, not DOM events).
      const drag = async (x, y, dy) => {
        await cdp.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: [{ x, y }] });
        for (let i = 1; i <= 12; i++) { await cdp.send('Input.dispatchTouchEvent', { type: 'touchMove', touchPoints: [{ x, y: y - dy * i / 12 }] }); await page.waitForTimeout(16); }
        await cdp.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] });
        await page.waitForTimeout(250);
      };
      const swipe = (dy) => drag(195, 480, dy);   // inside the People box (it ends near y=620)
      const pbox = await page.locator('.m-search .ppl-bounded').boundingBox();
      assert.ok(pbox.height <= 844 * 0.6 + 1 && pbox.height > 300, `phone: People box is about 60% of the screen: ${pbox.height}`);
      for (let i = 0; i < 6; i++) { await swipe(400); if (process.env.DEBUG_PHONE) console.log(i, await page.evaluate(() => JSON.stringify({ inner: document.querySelector('.m-search .ppl-bounded').scrollTop, outer: document.querySelector('.m-search-results').scrollTop, top: document.querySelector('.m-search .ppl-bounded').getBoundingClientRect().top }))); }
      if (process.env.DEBUG_PHONE) console.log(await page.evaluate(() => { const b = document.querySelector('.m-search .ppl-bounded'); return JSON.stringify({ st: b.scrollTop, sh: b.scrollHeight, ch: b.clientHeight, end: !!document.querySelector('.ppl-end'), rows: document.querySelectorAll('.m-search .ppl .m-search-hit').length, outer: document.querySelector('.m-search-results').scrollTop }); }));
      await page.waitForFunction(() => document.querySelectorAll('.m-search .ppl .m-search-hit').length === 23, null, { timeout: 15000 });
      assert.equal(reqs.filter(r => r.startsWith('people:2')).length, 1, `phone: page 2 once: ${reqs}`);
      const pos = await page.evaluate(() => ({ head: document.querySelector('.m-search .ppl-head').getBoundingClientRect().top, box: document.querySelector('.m-search-results').getBoundingClientRect().top }));
      const pb = await page.locator('.m-search .ppl-bounded').boundingBox();
      near(pos.head, pb.y, 2, 'phone: sticky header stays at the top of the People box');
      await shot(page, 'phone-2-scrolled');
      // Below the People box, a swipe on the rest of the screen reaches Chat and Mail.
      await drag(195, 830, 600);
      await page.waitForTimeout(300);
      const mailTop = await page.locator('.m-search h3', { hasText: 'Mail' }).first().boundingBox();
      assert.ok(mailTop && mailTop.y < 844, 'phone: Mail is reachable below People');
      await shot(page, 'phone-3-modules');
      // People chip: the whole list, no inner box.
      await page.locator('.m-search-chips button', { hasText: 'People' }).click();
      await page.waitForFunction(() => !document.querySelector('.m-search .ppl-bounded') && document.querySelector('.m-search .ppl-head'), null, { timeout: 10000 });
      assert.deepEqual(errors, [], 'no page errors (phone)');
      await page.context().close();
    }
    // ── Chat sidebar (desktop): search box → People under Conversations ──
    for (const theme of ['light', 'dark']) {
      const { page, errors, reqs, dms } = await newPage(browser, { width: 1440, height: 900, theme });
      await page.goto(`${BASE}/chat`);
      await page.waitForSelector('.room-search-box input', { timeout: 90000 });
      await page.waitForTimeout(1500);
      await page.locator('.room-search-box input').click();
      await page.keyboard.type('ratna', { delay: 40 });
      await page.waitForSelector('.ppl-side .ppl-head', { timeout: 20000 }).catch(async e => { await shot(page, 'sidebar-fail'); console.log(reqs, await page.locator('.room-search-box').innerHTML().catch(() => 'nobox')); throw e; });
      await page.waitForFunction(() => document.querySelectorAll('.ppl-side .room-person').length >= 20, null, { timeout: 20000 });
      assert.equal((await text(page, '.ppl-side .ppl-head')).replace(/\s+/g, ' ').trim().toUpperCase(), 'PEOPLE · 22', 'sidebar header carries the server total (the DM partner is not counted)');
      assert.equal(await page.locator('.ppl-side .room-person').count(), 20, 'sidebar: 20 rows first, not 8');
      assert.ok(reqs.includes('chatpeople:1:20'), `sidebar asked for 20 per page: ${reqs}`);
      assert.match(await text(page, '.ppl-side .nc-pos'), /^Finance · Accounting/, 'sidebar row shows Department · Division');
      assert.ok(!/NIK/.test(await page.locator('.ppl-side').innerText()), 'no NIK in the sidebar list');
      assert.equal(await page.locator('.ppl-side .ppl-mark').count(), 2, 'sidebar: both same-name colleagues in the same unit carry the tiebreaker, nobody else');
      await page.waitForTimeout(400);
      await shot(page, `sidebar-${theme}-1-top`);
      const scroller = await page.locator('.ppl-side').evaluateHandle(el => { for (let e = el.parentElement; e; e = e.parentElement) { const o = getComputedStyle(e).overflowY; if ((o === 'auto' || o === 'scroll') && e.scrollHeight > e.clientHeight) return e; } return null; });
      const sb = await scroller.asElement().boundingBox();
      await page.mouse.move(sb.x + sb.width / 2, sb.y + sb.height / 2);
      const fr = await frames(page, async () => { for (let i = 0; i < 6; i++) { await page.mouse.wheel(0, 300); await page.waitForTimeout(80); } });
      budget(fr, 'sidebar People scroll');
      await page.waitForFunction(() => document.querySelectorAll('.ppl-side .room-person').length === 22, null, { timeout: 15000 });
      assert.equal(reqs.filter(r => r.startsWith('chatpeople:2')).length, 1, `sidebar: page 2 once: ${reqs}`);
      const ht = await page.locator('.ppl-side .ppl-head').evaluate(e => e.getBoundingClientRect().top);
      near(ht, sb.y, 2, 'sidebar: sticky header at the top of the room list');
      await shot(page, `sidebar-${theme}-2-scrolled`);
      assert.equal(await page.locator('.ppl-side [role="listitem"]').count(), 22, 'sidebar rows are list items...');
      assert.equal(await page.locator('.ppl-side [role="list"] > [role="listitem"]').count(), 22, '...inside a role=list');
      assert.equal(await page.evaluate(() => window.__pplObservers.size), 0, 'sidebar: no observer left behind');
      // Real click on "Chat now" for the first row: the request carries the user id only.
      await page.locator('.ppl-side .room-person').first().scrollIntoViewIfNeeded();
      await page.locator('.ppl-side .room-person .chat-now-btn').first().click();
      await page.waitForFunction(() => true);
      await page.waitForTimeout(400);
      assert.deepEqual(dms, [{ recipientId: GUID('p1') }], 'Chat now opens the DM by user id');
      assert.deepEqual(errors, [], 'no page errors (sidebar)');
      await page.context().close();
    }
    console.log('chat-people-search.browser: ok');
  } finally { await browser.close(); }
})().catch(e => { console.error(e); process.exit(1); });

function near(a, b, tol, msg) { assert.ok(Math.abs(a - b) <= tol, `${msg}: ${a} vs ${b}`); }
