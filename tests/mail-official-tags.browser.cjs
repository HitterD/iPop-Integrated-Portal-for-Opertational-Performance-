// Official tags in the New Message window (BIGIS 473). Real Chromium, real mouse, keyboard and touch on the real Web app; the
// API is mocked in the browser (nothing real is touched) and records what the composer sends.
//
// Checked: the Tag menu says what each official tag does; picking sends officialTagIds, typing "[URGENT]" and personal tags do
// not; the line under the subject follows the strongest tag; a saved draft comes back with its chips; a reply leaves URGENT
// behind; on the phone the line sits above the tag row and nothing overflows.
//
// BASE=http://127.0.0.1:5173 node tests/mail-official-tags.browser.cjs   (needs the `playwright` package; SHOT_DIR saves pictures)
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');

const BASE = process.env.BASE || 'http://127.0.0.1:5173';
const SHOT = process.env.SHOT_DIR;
// The checks follow the switch of the effect texts.
const LIVE = /bool Live = true;/.test(fs.readFileSync(require('node:path').join(__dirname, '../src/IPop.Web/Services/MailTagEffect.cs'), 'utf8'));
const SHOTS_ONLY = process.env.SHOTS_ONLY === '1';   // pictures of an older build: no checks
if (SHOT) fs.mkdirSync(SHOT, { recursive: true });

const guid = n => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
const tagId = n => `5d1a000${n}-7a11-4c0e-9a10-6f4d0000000${n}`;
const tag = (id, name, color, description, isOfficial, sortOrder) => ({ id, name, color, description, isOfficial, sortOrder, isActive: true });
const TAGS = { official: [
  tag(tagId(1), 'KPI', '#3a86c8', 'Performance targets and KPI reporting', true, 10), tag(tagId(2), 'SIGN', '#2e9e5b', 'Needs a signature or approval', true, 20),
  tag(tagId(3), 'INFO', '#6f8290', 'For your information, no action', true, 30), tag(tagId(4), 'URGENT', '#e5372b', 'Needs attention today', true, 40)],
  mine: [tag(guid(70), 'Line 4', '#d19a2a', null, false, 100)], unread: {} };
const ME = { nik: '0001', name: 'Demo User', department: 'ICT', departmentCode: 'ICT', site: 'HQ', siteCode: 'HQ', email: 'demo@example.test', status: 'online', roles: [] };
const DIMAS = { id: guid(11), name: 'Dimas Aryasatya' };
const MAIL = { id: guid(1), subject: '[URGENT][KPI] Boiler 2 pressure alarm', folder: 'inbox' };
const DRAFT = { id: guid(2), subject: '[KPI] [URGENT] typed by hand', folder: 'draft', officialTagIds: [tagId(1)] };
const now = new Date().toISOString();
const summary = m => ({ id: m.id, senderId: DIMAS.id, senderName: DIMAS.name, senderNik: '', subject: m.subject, snippet: 'Pressure is above the limit.', receivedAt: now,
  isRead: true, isStarred: false, hasAttachment: false, threadCount: 1, isThreadRoot: true, threadRootId: null, labels: [], folder: m.folder });
const detail = m => ({ id: m.id, senderId: DIMAS.id, senderName: DIMAS.name, senderNik: '', subject: m.subject, body: '<p>Pressure is above the limit.</p>', isHtml: true,
  signature: null, sentAt: now, inReplyToId: null, threadRootId: null, threadCount: 1, isStarred: false, isRead: true, folder: m.folder, pdfExportRequestedBy: null,
  pdfExportRequestedAt: null, canReplyAll: true, senderIsActive: true, recipients: [{ userId: guid(99), name: ME.name, nik: '', email: ME.email, recipientType: 'to' }],
  attachments: [], deliveryState: [], isPinned: false, importance: 'normal', scheduledAt: null, isMuted: false, officialTagIds: m.officialTagIds || [] });

async function open(browser, { phone = false, theme = 'light', width = 1366, height = 768, reducedMotion = 'no-preference' } = {}) {
  const ctx = await browser.newContext({ viewport: phone ? { width: 390, height: 844 } : { width, height }, hasTouch: phone, isMobile: phone, reducedMotion, serviceWorkers: 'block' });
  await ctx.addInitScript(t => { try { localStorage.setItem('ipop-theme', t); localStorage.setItem('ipop.refresh', 'r'); } catch {} }, theme);
  const page = await ctx.newPage();
  page.setDefaultTimeout(15000);
  const errors = [], sent = [];
  page.on('pageerror', e => errors.push(e.message));
  await page.route('**/api/**', r => {
    const req = r.request(), u = new URL(req.url()), p = u.pathname, method = req.method();
    const json = body => r.fulfill({ contentType: 'application/json', body: JSON.stringify(body) });
    if (p === '/api/auth/refresh') return json({ accessToken: 'x.y.z', refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: false });
    if (p === '/api/directory/me') return json(ME);
    if (p === '/api/me/tutorials') return json({ mail: 'done' });   // no first-visit tour card over the window
    if (p === '/api/me/permissions') return json(['mail.send', 'mail.read']);
    if (p === '/api/mail/tags') return json(TAGS);
    if (p === '/api/mail/labels') return json([]);
    if (p === '/api/mail/counts') return json({ inboxUnread: 0, inboxTotal: 1, sentTotal: 0, draftTotal: 1, starredTotal: 0, archiveTotal: 0, trashTotal: 0, scheduledTotal: 0, inboxStarred: 0 });
    const list = p.match(/^\/api\/mail\/folders\/(\w+)$/);
    if (list) { const items = [MAIL, DRAFT].filter(m => m.folder === list[1]).map(summary); return json({ items, totalCount: items.length, page: 1, pageSize: 50, nextCursor: null }); }
    if (method !== 'GET' && (p.startsWith('/api/mail/drafts') || p === '/api/mail/send')) {
      if (method !== 'DELETE') sent.push({ path: p, ...JSON.parse(req.postData()) });
      return json({ success: true, mailId: guid(50), error: null });
    }
    const one = [MAIL, DRAFT].find(m => p === `/api/mail/${m.id}`);
    if (one) return json(detail(one));
    return r.fulfill({ status: 404, contentType: 'application/json', body: '{}' });
  });
  return { ctx, page, errors, sent };
}

const chips = page => page.$$eval('.mc-subj-in .mtag', els => els.map(e => e.textContent.trim()));
const subject = page => page.inputValue('.mc-subj .subject-input');
const item = (page, name) => page.locator('.mc-tagpop-it').filter({ has: page.locator('.mtag', { hasText: new RegExp(`^${name}$`) }) });
// The line under the subject (only when the switch is on).
const effect = (page, text) => LIVE ? page.waitForFunction(t => document.querySelector('.mc-eff')?.textContent.trim() === t, text) : null;
const settle = page => page.waitForFunction(() => document.getAnimations().filter(a => a.effect?.getTiming().iterations !== Infinity).every(a => a.playState !== 'running'), null, { timeout: 5000 }).catch(() => {});
const shot = async (page, name) => { if (SHOT) { await settle(page); await page.screenshot({ path: `${SHOT}/${name}.png` }); } };
const lastWith = async (page, sent, test) => { for (let i = 0; i < 100; i++) { const hit = sent.findLast(test); if (hit) return hit; await page.waitForTimeout(100); } throw new Error('not sent: ' + JSON.stringify(sent.map(s => [s.path, s.subject, s.officialTagIds]))); };

async function newMessage(page, phone) {
  await page.goto(`${BASE}/mail`, { waitUntil: 'domcontentloaded' });
  await page.waitForSelector(`[data-mail-row="${MAIL.id}"]`, { timeout: 60000 });
  if (phone) {   // the first-run cards of the phone app
    await page.locator('.m-onboarding header button', { hasText: 'Skip' }).tap();
    await page.addLocatorHandler(page.locator('.ph-npc'), () => page.locator('.ph-npc button', { hasText: /^(Not now|OK)$/ }).tap());
  }
  const btn = page.locator(phone ? '.mlx-fab' : '.mlx-compose, .mlx-rc[aria-label="New mail"]').locator('visible=true').first();
  await (phone ? btn.tap() : btn.click());
  await page.waitForSelector('.outlook-composer .subject-input');
}

async function desktop(browser, theme, width, height) {
  const { ctx, page, errors, sent } = await open(browser, { theme, width, height });
  await newMessage(page, false);
  await page.click('.mc-subj .subject-input');
  await page.keyboard.type('Changeover for line 4 today');
  await page.click('.mc-tagbtn');
  await page.waitForSelector('.mc-tagpop:not(.pending)');
  await shot(page, `menu-${width}-${theme}`);
  if (SHOTS_ONLY) { await item(page, 'URGENT').click(); await page.keyboard.press('Escape'); await shot(page, `picked-${width}-${theme}`); return ctx.close(); }

  const effects = await page.$$eval('.mc-tagpop-it', els => els.map(e => [e.querySelector('.mtag').textContent, e.querySelector('em')?.textContent ?? null]));
  assert.deepEqual(effects, [['KPI', 'Shows a normal pop-up'], ['SIGN', 'Notifies, and stays in Needs action until marked Done'],
    ['INFO', 'Goes to the list only, no pop-up'], ['URGENT', 'Notifies, and stays in Needs action until replied to or marked Done'], ['Line 4', null]].map(([n, e]) => [n, LIVE ? e : null]));
  assert.equal(await page.locator('.mc-tagpop', { hasText: 'no effect on notifications' }).count(), LIVE ? 1 : 0);
  assert.match(await page.locator('.mc-tagpop').innerText(), /Needs attention today/);
  const box = await page.locator('.mc-tagpop').boundingBox();
  assert.ok(box.x >= 0 && box.y >= 0 && box.x + box.width <= width && box.y + box.height <= height, 'the menu stays on the screen');
  assert.equal(await page.$eval('.mc-tagpop', e => e.scrollWidth > e.clientWidth), false, 'no sideways scroll');

  // Real keyboard: Space picks, focus stays, Escape closes the menu but not the window.
  await item(page, 'INFO').focus();
  await page.keyboard.press('Space');
  await effect(page, 'Goes to the list only, no pop-up');
  await page.waitForFunction(() => [...document.querySelectorAll('.mc-subj-in .mtag')].some(e => e.textContent.trim() === 'INFO'));
  await item(page, 'Line 4').click();
  await item(page, 'URGENT').click();
  await effect(page, 'Notifies, and stays in Needs action until replied to or marked Done');
  assert.equal(await page.locator('.mc-eff').count(), LIVE ? 1 : 0);
  await item(page, 'INFO').click(); await item(page, 'Line 4').click();
  await page.keyboard.press('Escape');
  await page.waitForSelector('.mc-tagpop', { state: 'detached' });
  assert.deepEqual(await chips(page), ['URGENT']);
  await shot(page, `picked-${width}-${theme}`);
  const picked = await lastWith(page, sent, s => s.subject === '[URGENT] Changeover for line 4 today');
  assert.deepEqual(picked.officialTagIds, [tagId(4)], 'the picked tag goes out as data');

  // Chip removed, the same thing typed by hand: text only.
  await page.click('.mc-subj-x');
  await page.waitForSelector('.mc-eff', { state: 'detached' });
  await page.fill('.mc-subj .subject-input', '');
  await page.click('.mc-subj .subject-input');
  await page.keyboard.type('[URGENT] typed');
  const typed = await lastWith(page, sent, s => s.subject === '[URGENT] typed');
  assert.deepEqual(typed.officialTagIds, []);
  assert.deepEqual(await chips(page), []);

  // Picking it now replaces the typed one.
  await page.click('.mc-tagbtn'); await page.waitForSelector('.mc-tagpop:not(.pending)');
  await item(page, 'URGENT').click();
  await page.waitForFunction(() => document.querySelector('.mc-subj .subject-input').value === 'typed');
  assert.deepEqual(errors, []);
  await ctx.close();
}

async function draftAndReply(browser) {
  const { ctx, page, errors, sent } = await open(browser);
  await page.goto(`${BASE}/mail?folder=draft`, { waitUntil: 'domcontentloaded' });
  await page.waitForSelector('[data-mail-row]', { timeout: 60000 });
  if (!await page.locator(`[data-mail-row="${DRAFT.id}"]`).count()) await page.locator('button, a').filter({ hasText: /^\s*Drafts/ }).locator('visible=true').first().click();
  await page.click(`[data-mail-row="${DRAFT.id}"]`);
  await page.waitForFunction(() => document.querySelector('.mc-subj .subject-input')?.value === '[URGENT] typed by hand', null, { timeout: 15000 });
  assert.deepEqual(await chips(page), ['KPI'], 'only the picked tag comes back as a chip');
  await page.click('.mc-subj .subject-input'); await page.keyboard.press('End'); await page.keyboard.type('!');
  assert.deepEqual((await lastWith(page, sent, s => s.subject === '[KPI] [URGENT] typed by hand!')).officialTagIds, [tagId(1)]);

  await page.goto(`${BASE}/mail?mailId=${MAIL.id}`, { waitUntil: 'domcontentloaded' });
  await page.waitForSelector('.mlx-read .thr-msg', { timeout: 60000 });
  await page.keyboard.press('r');
  const box = page.locator('.mlx-read [contenteditable="true"], .mlx-read textarea').locator('visible=true').first();
  await box.click(); await page.keyboard.type('On my way');
  await page.keyboard.press('Control+Enter');
  const reply = await lastWith(page, sent, s => s.path === '/api/mail/send');
  assert.equal(reply.subject, 'Re: [KPI] Boiler 2 pressure alarm', 'URGENT is not inherited, KPI stays visible');
  assert.ok(!reply.officialTagIds?.length);
  assert.deepEqual(errors, []);
  await ctx.close();
}

async function phone(browser, theme) {
  const { ctx, page, errors, sent } = await open(browser, { phone: true, theme, reducedMotion: 'reduce' });
  await newMessage(page, true);
  await page.locator('.mc-subj .subject-input').tap();
  await page.keyboard.type('Changeover today');
  await page.locator('.mc-tagq .mtag', { hasText: 'URGENT' }).tap();
  if (!SHOTS_ONLY) {
    await page.waitForFunction(() => document.querySelector('.mc-subj-in .mtag')?.textContent.trim() === 'URGENT');
    assert.equal(await page.locator('.mc-eff').count(), LIVE ? 1 : 0);
    if (LIVE) {
      const eff = await page.locator('.mc-eff').boundingBox(), row = await page.locator('.mc-tagq').boundingBox();
      assert.ok(eff.y + eff.height <= row.y + 1, 'the line sits above the tag row');
      assert.equal(await page.$eval('.mc-eff', e => getComputedStyle(e).animationName), 'none', 'reduced motion');
    }
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), 'no sideways scroll');
    assert.deepEqual((await lastWith(page, sent, s => s.subject === '[URGENT] Changeover today')).officialTagIds, [tagId(4)]);
    assert.deepEqual(errors, []);
  }
  await shot(page, `picked-390-${theme}`);
  await ctx.close();
}

(async () => {
  const browser = await chromium.launch();
  try {
    const runs = [() => desktop(browser, 'light', 1366, 768), () => phone(browser, 'light')];
    if (!SHOTS_ONLY) runs.push(() => draftAndReply(browser));
    if (SHOT) runs.push(() => desktop(browser, 'dark', 1366, 768), () => desktop(browser, 'light', 1920, 1080), () => phone(browser, 'dark'));
    // Two at a time: every page starts its own WebAssembly runtime.
    const lane = async () => { for (let run; (run = runs.shift());) await run(); };
    await Promise.all([lane(), lane()]);
    console.log('mail-official-tags: ok');
  } finally { await browser.close(); }
})().catch(e => { console.error(e); process.exit(1); });
