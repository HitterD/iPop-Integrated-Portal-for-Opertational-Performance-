// BIGIS 1069: the recipient suggestions (AppMemberPicker) in Mail. Real Chromium, real mouse and keys on the real Web app;
// the API is mocked in the browser. The list must not flicker while the mouse moves over it, the first Escape closes only
// the list, and nothing may stay behind on the page once the composer or the quick reply is gone.
//
// Needs the Web app served somewhere: BASE=http://127.0.0.1:5173. SHOT_DIR=<dir> saves screenshots; SOFT=1 reports
// every failed check instead of stopping at the first. Run: node tests/member-picker-popup.browser.cjs
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');

const BASE = process.env.BASE || 'http://127.0.0.1:5173';
const SHOT = process.env.SHOT_DIR;
if (SHOT) fs.mkdirSync(SHOT, { recursive: true });

const guid = n => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
const ME = { nik: '0001', name: 'Demo User', position: 'Engineer', department: 'ICT', departmentCode: 'ICT', site: 'HQ', siteCode: 'HQ',
  manager: null, email: 'demo@example.test', extension: null, location: null, status: 'online', roles: [] };
const PEOPLE = ['Budi Santoso', 'Budi Hartono', 'Budiman Saleh', 'Budiarti Lestari'].map((name, i) =>
  ({ nik: `P${i}`, name, position: 'Staff', department: 'Finance', userId: guid(20 + i), email: `p${i}@example.test`, site: 'HQ', photoId: null }));
const MAIL = { id: guid(1), senderId: guid(11), senderName: 'Victor Santoso', senderNik: 'VIC', subject: 'Server access' };
const AT = new Date(Date.now() - 600e3).toISOString();
const SUMMARY = { ...MAIL, snippet: 'Hello', receivedAt: AT, isRead: true, isStarred: false, hasAttachment: false, threadCount: 0, isThreadRoot: true, threadRootId: null, labels: [] };
const DETAIL = { ...MAIL, body: '<p>Hello</p>', isHtml: true, signature: null, sentAt: AT, inReplyToId: null, threadRootId: null, threadCount: 0,
  isStarred: false, isRead: true, folder: 'inbox', pdfExportRequestedBy: null, pdfExportRequestedAt: null, canReplyAll: true, senderIsActive: true,
  recipients: [{ userId: guid(99), name: ME.name, nik: ME.nik, email: ME.email, recipientType: 'to' }],
  attachments: [], deliveryState: [], isPinned: false, importance: 'normal', scheduledAt: null, isMuted: false };

async function mock(page) {
  await page.route('**/api/**', r => {
    const p = new URL(r.request().url()).pathname;
    const json = body => r.fulfill({ contentType: 'application/json', body: JSON.stringify(body) });
    const list = items => json({ items, totalCount: items.length, page: 1, pageSize: 50, nextCursor: null });
    if (p === '/api/auth/refresh') return json({ accessToken: 'x.y.z', refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: false });
    if (p === '/api/directory/me') return json(ME);
    if (p === '/api/directory/member-search') return json(PEOPLE);
    if (p === '/api/me/permissions' || p === '/api/mail/labels') return json([]);
    if (p === '/api/mail/folders/inbox') return list([SUMMARY]);
    if (p === '/api/mail/counts') return json({ inboxUnread: 0, inboxTotal: 1, sentTotal: 0, draftTotal: 0, starredTotal: 0, archiveTotal: 0, trashTotal: 0, scheduledTotal: 0, inboxStarred: 0 });
    if (p === `/api/mail/threads/${MAIL.id}`) return list([SUMMARY]);
    if (p === `/api/mail/${MAIL.id}`) return json(DETAIL);
    return r.fulfill({ status: 404, contentType: 'application/json', body: '{}' });
  });
}

(async () => {
  const browser = await chromium.launch();
  const failed = [];
  try {
    const ctx = await browser.newContext({ viewport: { width: 1500, height: 900 } });
    await ctx.addInitScript(() => { try { localStorage.setItem('ipop-theme', 'light'); localStorage.setItem('ipop.refresh', 'r'); } catch {} });
    const page = await ctx.newPage();
    const errors = [];
    page.on('pageerror', e => errors.push(e.message));
    page.on('console', m => { if (m.type() === 'error' && /Unhandled exception|crit:/.test(m.text())) errors.push(m.text().slice(0, 300)); });
    await mock(page);

    const check = (ok, what) => { if (ok) return; if (!process.env.SOFT) assert.fail(what); failed.push(what); console.log('FAIL', what); };
    const shot = name => SHOT ? page.screenshot({ path: `${SHOT}/${name}.png` }) : null;
    const pop = page.locator('.member-picker-pop'), composer = page.locator('.outlook-composer:not(.minimized)'), quick = page.locator('#mail-quick-reply');
    const settle = () => page.waitForTimeout(250);
    const gone = async what => { await settle(); check(await pop.count() === 0, `${what}: the list is gone`); };
    const type = async input => { await input.click(); await input.pressSequentially('budi', { delay: 20 }); await pop.first().waitFor({ timeout: 10000 }); await settle(); };
    const goMail = async () => { await page.goto(`${BASE}/mail`); await page.waitForSelector(`[data-mail-row="${MAIL.id}"]`, { timeout: 60000 }); };
    const newMessage = async () => { await page.locator('.mlx-compose:visible, .mlx-rc[title="New mail"]:visible').first().click(); await composer.waitFor(); };
    const discard = async () => {   // ✕; a kept draft may ask first
      await composer.locator('.head-actions button').last().click();
      await settle();
    };
    const field = name => composer.locator('.member-picker-input input').nth({ To: 0, Cc: 1, Bcc: 2 }[name]);
    const escapeList = async (what, input, box) => {
      await type(input);
      await page.keyboard.press('Escape');
      await gone(`${what}, first Escape`);
      check(await box.isVisible(), `${what}: the first Escape keeps the editor open`);
      check(await input.evaluate(el => el === document.activeElement).catch(() => false), `${what}: focus stays in the box`);
    };

    // 1. The mouse moves over the names: opacity stays 1, the opening animation never runs again, the click picks.
    await goMail(); await newMessage(); await type(field('To'));
    await pop.evaluate(el => {
      window.seen = { min: 1, starts: 0, moved: 0 };
      el.addEventListener('animationstart', () => window.seen.starts++);
      new MutationObserver(l => { for (const m of l) if ([...m.addedNodes].includes(el)) window.seen.moved++; }).observe(document.body, { childList: true });
      const tick = () => { window.seen.min = Math.min(window.seen.min, +getComputedStyle(el).opacity); if (el.isConnected) requestAnimationFrame(tick); };
      tick();
    });
    const b = await pop.boundingBox();
    for (let i = 0; i < 40; i++) {
      await page.mouse.move(b.x + 40 + (i % 8) * 12, b.y + 15 + (i * 17) % (b.height - 30));
      if (i === 25) await shot('1-hover');
      await page.waitForTimeout(16);
    }
    const seen = await page.evaluate(() => window.seen);
    check(seen.min === 1 && seen.starts === 0 && seen.moved === 0, `no flicker while hovering: ${JSON.stringify(seen)}`);
    const second = page.locator('.member-picker-opt').nth(1);
    await second.hover();
    check(await second.getAttribute('aria-selected') === 'true', 'the name under the mouse is the active one');
    await second.click();
    await gone('pick with the mouse');
    check(/Budi Hartono/.test(await composer.innerText()), 'the clicked name is added');

    // 2. Escape: first the list, then the composer. In To, Cc and Bcc.
    for (const name of ['Cc', 'Bcc']) await composer.getByRole('button', { name, exact: true }).click();
    for (const name of ['To', 'Cc', 'Bcc']) {
      await escapeList(name, field(name), composer);
      if (name === 'To') await shot('2-after-first-escape');
      if (!await composer.isVisible()) { await page.locator('.outlook-composer .head-actions button[title="Restore"]').click(); await composer.waitFor(); }
    }
    await page.keyboard.press('Escape');
    await settle();
    check(!await composer.isVisible(), 'the second Escape closes the composer');
    await gone('second Escape');

    // 3. Leaving the box closes the list; the typed text stays.
    await goMail(); await newMessage(); await type(field('To'));
    await composer.locator('.composer-head .title').click();
    await gone('leaving the box');
    check(await field('To').inputValue() === 'budi', 'the typed text stays');
    await page.keyboard.press('Escape');
    await gone('Escape after leaving the box');
    await shot('3-escape-after-leaving');

    // 4. ✕ with the list open leaves nothing on "Select a message".
    await goMail(); await newMessage(); await type(field('To'));
    await discard();
    await gone('closed with X');
    await shot('4-closed-with-x');

    // 5. The composer is removed by the keyboard while the list is open and focused (nothing blurs first).
    await goMail(); await newMessage(); await type(field('To'));
    await page.evaluate(() => { const x = [...document.querySelectorAll('.outlook-composer .head-actions button')].pop(); x.click(); });
    await gone('composer removed while the box has the focus');

    // 6. Quick reply, switched to Forward: the second Escape and ✕ both leave nothing behind.
    const toolbar = title => page.locator(`button.mlx-pbtn[title="${title}"]`).click();
    const quickBox = quick.locator('.member-picker-input input').first();
    await goMail();
    await page.click(`[data-mail-row="${MAIL.id}"]`);
    for (const mode of ['reply', 'forward']) {
      const open = async () => { if (await quick.isVisible()) return; await toolbar('Reply (R)'); await quick.waitFor(); if (mode === 'forward') await toolbar('Forward (F)'); await settle(); };
      await open();
      await escapeList(`quick ${mode}`, quickBox, quick);
      if (await quick.isVisible()) await page.keyboard.press('Escape');
      await settle();
      check(!await quick.isVisible(), `quick ${mode}: the second Escape closes it`);
      await open();
      await type(quickBox);
      await shot(`5-quick-${mode}`);
      await quick.locator('button[aria-label="Close quick reply"]').click();
      await gone(`quick ${mode} closed with X`);
    }

    // 7. The full editor, opened from a reply and by Forward.
    await toolbar('Reply (R)');
    await quick.locator('button[aria-label="Open full editor"]').click();
    await composer.waitFor();
    await escapeList('full reply', field('To'), composer);
    await goMail();
    await page.click(`[data-mail-row="${MAIL.id}"]`);
    await toolbar('Forward (F)');
    await composer.waitFor();
    await escapeList('full forward', field('To'), composer);

    check(errors.length === 0, `no page errors: ${errors.join(' | ')}`);
    if (failed.length) { console.log(`${failed.length} checks failed`); process.exitCode = 1; }
    else console.log('member-picker-popup: all real mouse and keyboard checks passed');
  } finally {
    await browser.close();
  }
})().catch(e => { console.error(e); process.exit(1); });
