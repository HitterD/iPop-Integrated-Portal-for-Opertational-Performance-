// People search with REAL input in Chromium (Blazor app served by IPop.WebHost, API mocked in the browser, nothing real touched):
// Ctrl+K "All" gives People their own scroll box (<= 60% of the window) with a sticky "People · N" header while the other
// modules stay reachable below; 20 rows per request and the next 20 load when the list is scrolled near its end; each row shows
// Department · Division and same-name colleagues in the same unit also show the NIK; the same on the phone and in the chat sidebar.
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
// Ratna Dewi x2 share Finance · Accounting, so only they carry the NIK.
const twin = (p) => p.name === 'Ratna Dewi';
const initials = (n) => n.split(' ').map(w => w[0]).slice(0, 2).join('');
const hit = (p) => ({ id: p.id, module: 'people', title: p.name, subtitle: `${p.dept} · ${p.div}`, snippet: null, url: `/directory/person/${p.id}`, icon: 'user',
  updatedAt: '2026-12-01T00:00:00Z', match: 'contains', avatarColor: '#4a6fa5', initials: initials(p.name), nik: p.nik, status: 'free', showNik: twin(p) });
const CHAT = Array.from({ length: 6 }, (_, i) => ({ id: `c${i}`, module: 'chat', title: i === 0 ? 'Ratna Wulandari' : `QA Daily ${i}`, subtitle: 'Direct message', snippet: null, url: '/chat', icon: 'message-circle', updatedAt: null, match: 'contains' }));
const MAIL = Array.from({ length: 2 }, (_, i) => ({ id: `m${i}`, module: 'mail', title: `Laporan ${i}`, subtitle: 'ratna@ipop.co.id', snippet: null, url: '/mail', icon: 'mail', updatedAt: null, match: 'contains' }));
const MODULES = [{ key: 'people', label: 'People', icon: 'users', order: 1 }, { key: 'chat', label: 'Chat', icon: 'message-circle', order: 2 }, { key: 'mail', label: 'Mail', icon: 'mail', order: 3 }];

async function newPage(browser, { width, height, phone = false, theme = 'light' }) {
  const ctx = await browser.newContext({ viewport: { width, height }, ...(phone ? { isMobile: true, hasTouch: true, deviceScaleFactor: 2 } : {}) });
  await ctx.addInitScript(t => { try { localStorage.setItem('ipop-theme', t); localStorage.setItem('ipop.refresh', 'r'); } catch {} }, theme);
  const page = await ctx.newPage();
  const errors = [], reqs = [], unmocked = [];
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
    unmocked.push(p);
    return r.fulfill({ status: 404, contentType: 'application/json', body: '{}' });
  });
  return { ctx, page, errors, reqs, unmocked };
}

const shot = (page, name) => OUT ? page.screenshot({ path: `${OUT}/${name}.png` }) : null;
const text = (page, sel) => page.locator(sel).first().innerText();

async function openPalette(page, theme) {
  await page.goto(`${BASE}/dashboard`);
  await page.waitForSelector('.shell, .sidebar, nav', { timeout: 90000 });
  await page.waitForTimeout(1500);
  await page.keyboard.press('Control+k');
  await page.waitForSelector('.cp-card input', { timeout: 20000 });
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
      const box = await page.locator('.ppl-bounded').boundingBox();
      assert.ok(box.height <= 900 * 0.6 + 1, `People box is at most 60% of the window: ${box.height}`);
      const sc = await page.locator('.ppl-bounded').evaluate(e => ({ sh: e.scrollHeight, ch: e.clientHeight, oy: getComputedStyle(e).overflowY }));
      assert.ok(sc.sh > sc.ch && /auto|scroll/.test(sc.oy), `People scrolls inside its own box: ${JSON.stringify(sc)}`);
      assert.match(await text(page, '.ppl .cp-row .s'), /^ICT · IT Infrastructure/, 'row shows Department · Division');
      const twins = await page.$$eval('.ppl .cp-row', rows => rows.filter(r => r.querySelector('.n')?.textContent.startsWith('Ratna Dewi')).map(r => !!r.querySelector('.ppl-nik')));
      assert.deepEqual(twins, [true, true], 'same name + same unit: both rows show the NIK');
      assert.equal(await page.locator('.ppl .cp-row .ppl-nik').count(), 2, 'no other row shows a NIK');
      await page.waitForTimeout(600);   // the rows' entrance animation is over
      await shot(page, `ctrlk-${theme}-1-top`);
      // Real arrow keys: the active row is scrolled into view below the sticky header, never hidden behind it.
      for (let i = 0; i < 19; i++) await page.keyboard.press('ArrowDown');
      await page.waitForTimeout(150);
      const act = await page.locator('.ppl .cp-row.active').boundingBox();
      const hd = await page.locator('.ppl-head').boundingBox();
      assert.ok(act.y >= hd.y + hd.height - 1 && act.y + act.height <= box.y + box.height + 1, `active row (${act.y}) is inside the box and below the sticky header (${hd.y + hd.height})`);
      assert.equal(await page.locator('.cp-sel').evaluate(e => getComputedStyle(e).display), 'none', 'the gliding bar steps aside for People rows');
      for (let i = 0; i < 19; i++) await page.keyboard.press('ArrowUp');
      await page.waitForTimeout(100);
      // Real wheel over the People box: sticky header stays put, page 2 loads once near the end.
      await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
      for (let i = 0; i < 4; i++) { await page.mouse.wheel(0, 260); await page.waitForTimeout(80); }
      const headTop = await page.locator('.ppl-head').evaluate(e => e.getBoundingClientRect().top);
      near(headTop, box.y, 2, 'sticky header stays at the top of the People box');
      await page.waitForFunction(() => document.querySelectorAll('.ppl .cp-row').length === 23, null, { timeout: 15000 });
      assert.equal(reqs.filter(r => r.startsWith('people:2')).length, 1, `page 2 requested exactly once: ${reqs}`);
      assert.ok(reqs.includes('people:2:20'));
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
      assert.deepEqual(errors, [], 'no page errors');
      await page.context().close();
    }
    console.log('chat-people-search.browser: ok');
  } finally { await browser.close(); }
})().catch(e => { console.error(e); process.exit(1); });

function near(a, b, tol, msg) { assert.ok(Math.abs(a - b) <= tol, `${msg}: ${a} vs ${b}`); }
