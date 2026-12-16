// BIGIS 104: the Mail reading pane follows the message picked in the list. Real Chromium, real mouse clicks and keys on the
// real Web app; the API is mocked in the browser (nothing real is touched), so CI can run it.
//
// Scenario (the owner's screenshot): Hasby's message (11:46) and Victor's answer to it (11:54) are BOTH unread in the inbox.
// Opening Hasby's must show Hasby on top, open; Victor's newer reply must not be rendered, fetched, marked read or given a
// read receipt. Opening Victor's shows the whole conversation as usual.
//
// Needs the Web app served somewhere: BASE=http://127.0.0.1:5173 (dotnet run --project src/IPop.WebHost --urls ...).
// SHOT_DIR=<dir> also saves screenshots. Run: node tests/mail-thread-selected.browser.cjs   (needs the `playwright` package)
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');

const BASE = process.env.BASE || 'http://127.0.0.1:5173';
const SHOT = process.env.SHOT_DIR;
if (SHOT) fs.mkdirSync(SHOT, { recursive: true });

const ME = { nik: '0001', name: 'Demo User', position: 'Engineer', department: 'ICT', departmentCode: 'ICT', site: 'HQ', siteCode: 'HQ',
  manager: null, email: 'demo@example.test', extension: null, location: null, status: 'online', roles: [] };
const guid = n => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
const VIC = { id: guid(11), nik: 'VIC', name: 'Victor Santoso' }, HAS = { id: guid(12), nik: 'HAS', name: 'Hasby Fachrul Haqqi An-Nahrowi' };
const SUBJECT = 'Re: access server ubuntu - koreksi IP';
const now = Date.now();
const ids = { root: guid(1), reply: guid(2), answer: guid(3) };
// The thread, oldest first: Victor's root, Hasby's reply (11:46), Victor's answer to it (11:54).
const MAILS = [
  { id: ids.root, from: VIC, min: 60, body: 'Root: access server ubuntu', read: true, threadRootId: null, inReplyToId: null, threadCount: 2 },
  { id: ids.reply, from: HAS, min: 24, body: 'Hasby: Akses dari Karawang sudah ditambahkan', read: false, threadRootId: ids.root, inReplyToId: ids.root, threadCount: 0 },
  { id: ids.answer, from: VIC, min: 16, body: 'Victor: Thank you saya sudah bisa akses', read: false, threadRootId: ids.root, inReplyToId: ids.reply, threadCount: 0 },
];

const at = m => new Date(now - m.min * 60e3).toISOString();
const summary = m => ({ id: m.id, senderId: m.from.id, senderName: m.from.name, senderNik: m.from.nik, subject: SUBJECT, snippet: m.body, receivedAt: at(m),
  isRead: m.read, isStarred: false, hasAttachment: false, threadCount: m.threadCount, isThreadRoot: m.threadRootId === null, threadRootId: m.threadRootId, labels: [] });
const detail = m => ({ id: m.id, senderId: m.from.id, senderName: m.from.name, senderNik: m.from.nik, subject: SUBJECT, body: `<p>${m.body}</p>`, isHtml: true,
  signature: null, sentAt: at(m), inReplyToId: m.inReplyToId, threadRootId: m.threadRootId, threadCount: m.threadCount, isStarred: false, isRead: m.read,
  folder: 'inbox', pdfExportRequestedBy: null, pdfExportRequestedAt: null, canReplyAll: true, senderIsActive: true,
  recipients: [{ userId: guid(99), name: ME.name, nik: ME.nik, email: ME.email, recipientType: m.from === HAS ? 'cc' : 'to' }],
  attachments: [], deliveryState: [], isPinned: false, importance: 'normal', scheduledAt: null, isMuted: false });
const newestFirst = () => [...MAILS].sort((a, b) => a.min - b.min);

async function newPage(browser, viewport) {
  const ctx = await browser.newContext({ viewport });
  await ctx.addInitScript(() => { try { localStorage.setItem('ipop-theme', 'light'); localStorage.setItem('ipop.refresh', 'r'); } catch {} });
  const page = await ctx.newPage();
  const errors = [], calls = [];
  page.on('pageerror', e => errors.push(e.message));
  await page.route('**/api/**', r => {
    const req = r.request(), u = new URL(req.url()), p = u.pathname, method = req.method();
    const json = body => r.fulfill({ contentType: 'application/json', body: JSON.stringify(body) });
    if (p === '/api/auth/refresh') return json({ accessToken: 'x.y.z', refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: false });
    if (p === '/api/directory/me') return json(ME);
    if (p === '/api/me/permissions') return json([]);
    if (p.startsWith('/api/mail')) calls.push(`${method} ${p}`);
    if (p === '/api/mail/folders/inbox') return json({ items: newestFirst().map(summary), totalCount: 3, page: 1, pageSize: 50, nextCursor: null });
    if (p === '/api/mail/counts') return json({ inboxUnread: MAILS.filter(m => !m.read).length, inboxTotal: 3, sentTotal: 0, draftTotal: 0, starredTotal: 0, archiveTotal: 0, trashTotal: 0, scheduledTotal: 0, inboxStarred: 0 });
    if (p === '/api/mail/labels') return json([]);
    if (p === `/api/mail/threads/${ids.root}`) return json({ items: newestFirst().map(summary), totalCount: 3, page: 1, pageSize: 50, nextCursor: null });
    const one = MAILS.find(m => p === `/api/mail/${m.id}`);
    if (one) return json(detail(one));
    const act = MAILS.find(m => p === `/api/mail/${m.id}/read`);
    if (act && method === 'POST') { act.read = true; return json({ success: true, id: act.id, error: null }); }
    if (MAILS.some(m => p === `/api/mail/${m.id}/seen`) && method === 'POST') return json({ recorded: true, seenAt: new Date().toISOString() });
    return r.fulfill({ status: 404, contentType: 'application/json', body: '{}' });
  });
  return { ctx, page, errors, calls };
}

(async () => {
  const browser = await chromium.launch();
  try {
    const { page, errors, calls } = await newPage(browser, { width: 1500, height: 900 });
    const rows = async () => page.waitForSelector(`[data-mail-row="${ids.reply}"]`, { timeout: 60000 });
    const stack = () => page.$$eval('.mlx-read .thr-msg', els => els.map(e => ({ id: e.dataset.thrId, open: e.classList.contains('open'), top: e.classList.contains('newest') })));
    const waitTop = id => page.waitForFunction(i => document.querySelector('.mlx-read .thr-msg')?.dataset.thrId === i, id, { timeout: 30000 });
    const absent = async id => assert.equal(await page.locator(`.mlx-read [data-thr-id="${id}"]`).count(), 0, `${id} must not be rendered`);
    const shot = name => SHOT ? page.screenshot({ path: `${SHOT}/${name}.png` }) : null;
    const unread = () => { MAILS.forEach(m => { if (m.id !== ids.root) m.read = false; }); calls.length = 0; };

    // ── 1. click Hasby's row: Hasby on top and open, Victor's reply nowhere ──
    unread();
    await page.goto(`${BASE}/mail`);
    await rows();
    await page.click(`[data-mail-row="${ids.reply}"]`);
    await waitTop(ids.reply);
    await page.waitForSelector('.mlx-read .thr-msg.newest .thr-body .mrd-body, .mlx-read .thr-msg.newest .thr-body p', { timeout: 30000 });
    await page.waitForFunction(() => document.querySelectorAll('.mlx-read .thr-msg').length === 2, null, { timeout: 30000 });   // the thread has filled in
    const s = await stack();
    assert.deepEqual(s.map(x => x.id), [ids.reply, ids.root], 'Hasby on top, only older ones below');
    assert.ok(s[0].open && s[0].top, 'the selected message is open');
    assert.ok(!s[1].open, 'earlier messages stay folded');
    await absent(ids.answer);
    assert.match(await page.locator('.mlx-read .thr-earlier').innerText(), /Earlier · 1 message/);
    assert.match(await page.locator('.mlx-read .mlx-tcount').innerText(), /2 messages/);
    await shot('1-hasby-selected');
    await page.waitForTimeout(3500);   // longer than the 2 s "seen" window
    assert.ok(calls.includes(`POST /api/mail/${ids.reply}/read`) && calls.includes(`POST /api/mail/${ids.reply}/seen`), `Hasby's mark-read and receipt were sent (positive control): ${calls}`);
    assert.equal(calls.filter(c => c.includes(ids.answer)).length, 0, `nothing at all asked for Victor's newer reply: ${calls}`);
    assert.equal(MAILS[2].read, false, "Victor's reply is still unread");

    // ── 2. the Reply button answers Hasby's message, not the newer reply ──
    await page.click('button.mlx-pbtn[title="Reply (R)"]');
    await page.waitForSelector('.mqr textarea');
    assert.match(await page.locator('.mqr').first().innerText(), /Hasby/i, 'the reply goes to Hasby, whose message is open');
    await page.keyboard.press('Escape');

    // ── 3. click Victor's row: the whole conversation, newest on top, like before ──
    unread();
    await page.click(`[data-mail-row="${ids.answer}"]`);
    await waitTop(ids.answer);
    await page.waitForFunction(() => document.querySelectorAll('.mlx-read .thr-msg').length === 3, null, { timeout: 30000 });
    assert.deepEqual((await stack()).map(x => x.id), [ids.answer, ids.reply, ids.root]);
    await page.waitForTimeout(3500);
    assert.ok(calls.includes(`POST /api/mail/${ids.answer}/read`) && calls.includes(`POST /api/mail/${ids.answer}/seen`), `Victor's own message is read and receipted once opened: ${calls}`);
    await shot('2-victor-selected');

    // ── 4. J / K walk the list; the pane follows each pick ──
    await page.locator('.mlx-read').click({ position: { x: 5, y: 5 } }).catch(() => {});
    await page.keyboard.press('j');   // next row down the list: Hasby's (11:46 under 11:54)
    await waitTop(ids.reply);
    await absent(ids.answer);
    await page.keyboard.press('k');
    await waitTop(ids.answer);
    assert.match(await page.locator('.mlx-pos').innerText(), /\d+ of \d+/);

    // ── 5. a link to Hasby's message (notification / search) opens that message, not the newest ──
    unread();
    await page.goto(`${BASE}/mail?mailId=${ids.reply}`);
    await waitTop(ids.reply);
    await absent(ids.answer);
    await page.waitForTimeout(3500);
    assert.equal(calls.filter(c => c.includes(ids.answer)).length, 0, `a deep link to Hasby's message never touches Victor's reply: ${calls}`);

    // ── 6. phone layout: tapping the row opens the same thing ──
    unread();
    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto(`${BASE}/mail`);
    const skip = page.locator('.m-onboarding header button', { hasText: 'Skip' });
    if (await skip.waitFor({ timeout: 8000 }).then(() => true, () => false)) await skip.click();   // the first phone visit shows the welcome sheet
    await rows();
    await page.click(`[data-mail-row="${ids.reply}"]`);
    await waitTop(ids.reply);
    await absent(ids.answer);
    await page.waitForTimeout(3500);
    assert.equal(calls.filter(c => c.includes(ids.answer)).length, 0, `phone: nothing asked for Victor's reply: ${calls}`);
    await shot('3-phone-hasby');

    assert.deepEqual(errors, [], 'no page errors');
    console.log('mail-thread-selected: all real-click checks passed');
  } finally {
    await browser.close();
  }
})().catch(e => { console.error(e); process.exit(1); });
