// BIGIS 104, real clicks in a real browser against a LOCAL stack (not run in CI: it needs the API, the web host and a
// throw-away Postgres; the CI-run guard for the same rules is tests/IPop.Tests/MailThreadSelectedTests.cs).
//
// Scenario (the owner's screenshot): Hasby's message (11:46) and Victor's answer to it (11:54) are BOTH unread in the
// inbox. Opening Hasby's must show Hasby on top, open; Victor's newer reply must not be rendered, fetched, marked
// read or given a read receipt. Opening Victor's shows the whole conversation as usual.
//
//   docker run -d --name ipop-bigis104-pg -e POSTGRES_USER=ipop -e POSTGRES_PASSWORD=ipop_dev_only -e POSTGRES_DB=ipop -p 55104:5432 postgres:17-alpine
//   (API on :5083 with ConnectionStrings__IPopDb pointing at it, Bootstrap__AdminPassword set, Workers__Outbound=false; web host on :5103)
//   ADMIN_PW=... PG_CONTAINER=ipop-bigis104-pg NODE_PATH=<dir with playwright> node tests/mail-thread-selected.browser.cjs
//
// Seeds its own users and mails with SQL, logs in as ipopadmin (the reader), and removes what it seeded.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const { execFileSync } = require('node:child_process');
const { randomUUID } = require('node:crypto');

const BASE = process.env.BASE || 'http://localhost:5103';
const PG = process.env.PG_CONTAINER || 'ipop-bigis104-pg';
const PW = process.env.ADMIN_PW;
if (!PW) throw new Error('ADMIN_PW (the ipopadmin bootstrap password) is required');

const sql = (text) => execFileSync('docker', ['exec', '-i', PG, 'psql', '-U', 'ipop', '-d', 'ipop', '-v', 'ON_ERROR_STOP=1', '-At', '-F', '|'], { input: text, encoding: 'utf8' }).trim();

const ids = { vic: randomUUID(), has: randomUUID(), root: randomUUID(), reply: randomUUID(), answer: randomUUID() };
const SUBJECT = 'Re: access server ubuntu - koreksi IP';
const admin = () => sql(`select "Id" from "Users" where "Nik"='ipopadmin'`);

function seed() {
  const me = admin();
  const user = (id, nik, name) => `insert into "Users"("Id","Nik","Name","Email","MustChangePassword","IsActive","FailedLoginCount","CreatedAt","UpdatedAt") values ('${id}','${nik}','${name}','${nik}@santos.test',false,true,0,now(),now());`;
  const mail = (id, sender, minutesAgo, body, extra = '') => `insert into "Mails"("Id","SenderId","Subject","Body","IsHtml","ThreadCount","Status","HasAttachment","CreatedAt","SentAt","UpdatedAt" ${extra ? ',' + extra.split('=')[0] : ''}) values ('${id}','${sender}','${SUBJECT}','<p>${body}</p>',true,0,'sent',false,now()-interval '${minutesAgo} minutes',now()-interval '${minutesAgo} minutes',now() ${extra ? ',' + extra.split('=')[1] : ''});`;
  const rcpt = (mailId, user, type, folder, read) => `insert into "MailRecipients"("Id","MailId","UserId","RecipientType","Folder","IsStarred","IsRead","DeliveredAt","CreatedAt") values (gen_random_uuid(),'${mailId}','${user}','${type}','${folder}',false,${read},now(),now());`;
  sql([
    `update "Users" set "MustChangePassword"=false where "Nik"='ipopadmin';`,
    // Receipts exist only for mail sent after this instant; the seeded mails must count.
    `insert into "AppSettings"("Key","ValueJson","UpdatedAt") values ('mail.receipts.trackedSince','"2020-01-01T00:00:00Z"',now()) on conflict ("Key") do update set "ValueJson"=excluded."ValueJson";`,
    user(ids.vic, 'B104VIC', 'Victor Santoso'), user(ids.has, 'B104HAS', 'Hasby Fachrul Haqqi An-Nahrowi'),
    mail(ids.root, ids.vic, 60, 'Root: access server ubuntu'),
    mail(ids.reply, ids.has, 24, 'Hasby: Akses dari Karawang sudah ditambahkan', `"InReplyToId"='${ids.root}'`),
    mail(ids.answer, ids.vic, 16, 'Victor: Thank you saya sudah bisa akses', `"InReplyToId"='${ids.reply}'`),
    `update "Mails" set "ThreadRootId"='${ids.root}' where "Id" in ('${ids.reply}','${ids.answer}');`,
    `update "Mails" set "ThreadCount"=2 where "Id"='${ids.root}';`,
    rcpt(ids.root, ids.vic, 'from', 'sent', true), rcpt(ids.root, me, 'to', 'inbox', true), rcpt(ids.root, ids.has, 'to', 'inbox', true),
    rcpt(ids.reply, ids.has, 'from', 'sent', true), rcpt(ids.reply, ids.vic, 'to', 'inbox', true), rcpt(ids.reply, me, 'cc', 'inbox', false),
    rcpt(ids.answer, ids.vic, 'from', 'sent', true), rcpt(ids.answer, ids.has, 'to', 'inbox', true), rcpt(ids.answer, me, 'cc', 'inbox', false),
  ].join('\n'));
}

function cleanup() {
  const all = Object.entries(ids).filter(([k]) => ['root', 'reply', 'answer'].includes(k)).map(([, v]) => `'${v}'`).join(',');
  sql(`delete from "MailRecipients" where "MailId" in (${all}); delete from "Mails" where "Id" in (${all}); delete from "Users" where "Id" in ('${ids.vic}','${ids.has}');`);
}

const state = (id) => sql(`select "IsRead","SeenAt" is not null from "MailRecipients" where "MailId"='${id}' and "UserId"='${admin()}'`);
const reset = () => sql(`update "MailRecipients" set "IsRead"=false,"ReadAt"=null,"SeenAt"=null where "UserId"='${admin()}' and "MailId" in ('${ids.reply}','${ids.answer}');`);

(async () => {
  seed();
  const browser = await chromium.launch({ headless: true });
  const errors = [];
  try {
    const ctx = await browser.newContext({ viewport: { width: 1500, height: 900 } });
    const page = await ctx.newPage();
    const calls = [];
    page.on('request', r => { if (r.url().includes('/api/mail')) calls.push(`${r.method()} ${new URL(r.url()).pathname}`); });
    page.on('pageerror', e => errors.push(e.message));

    // Real sign-in.
    await page.goto(`${BASE}/login`);
    await page.fill('#nik', 'ipopadmin');
    await page.fill('#pwd', PW);
    await page.click('button.btn[type=submit]');
    await page.waitForURL(u => !u.pathname.startsWith('/login'), { timeout: 30000 });

    const open = async (url) => { await page.goto(url); await page.waitForSelector(`[data-mail-row="${ids.reply}"]`, { timeout: 30000 }); };
    const stack = () => page.$$eval('.mlx-read .thr-msg', els => els.map(e => ({ id: e.dataset.thrId, open: e.classList.contains('open'), top: e.classList.contains('newest') })));
    const waitTop = async (id) => page.waitForFunction(i => document.querySelector('.mlx-read .thr-msg')?.dataset.thrId === i, id, { timeout: 15000 });

    // ── 1. click Hasby's row: Hasby on top and open, Victor's reply nowhere ──
    reset(); calls.length = 0;
    await open(`${BASE}/mail`);
    await page.click(`[data-mail-row="${ids.reply}"]`);
    await waitTop(ids.reply);
    await page.waitForSelector('.mlx-read .thr-msg.newest .mrd-body, .mlx-read .thr-msg.newest .thr-body p', { timeout: 15000 });
    let s = await stack();
    assert.deepEqual(s.map(x => x.id), [ids.reply, ids.root], 'Hasby on top, only older ones below');
    assert.ok(s[0].open && s[0].top, 'the selected message is open');
    assert.ok(!s[1].open, 'earlier messages stay folded');
    assert.equal(await page.locator(`.mlx-read [data-thr-id="${ids.answer}"]`).count(), 0, "Victor's newer reply is not rendered");
    assert.match(await page.locator('.mlx-read .thr-earlier').innerText(), /Earlier · 1 message/);
    assert.match(await page.locator('.mlx-read .mlx-tcount').innerText(), /2 messages/);
    await page.screenshot({ path: process.env.SHOT_DIR ? `${process.env.SHOT_DIR}/1-hasby-selected.png` : undefined });
    await page.waitForTimeout(3500);   // longer than the 2 s "seen" window
    assert.equal(calls.filter(c => c.includes(ids.answer)).length, 0, `nothing asked for Victor's reply: ${calls}`);
    assert.equal(state(ids.answer), 'f|f', "Victor's reply is still unread and has no read receipt");
    assert.equal(state(ids.reply), 't|t', "Hasby's message is marked read and its receipt is recorded (positive control)");
    assert.ok(calls.includes(`POST /api/mail/${ids.reply}/read`) && calls.includes(`POST /api/mail/${ids.reply}/seen`), `Hasby's mark-read and seen were sent: ${calls}`);

    // ── 2. the Reply button answers Hasby's message, not the newer reply ──
    await page.click('button.mlx-pbtn[title="Reply (R)"]');
    await page.waitForSelector('.mqr textarea');
    assert.match(await page.locator('.mqr').first().innerText(), /Hasby/i, 'the reply goes to Hasby, whose message is open');
    await page.keyboard.press('Escape');

    // ── 3. click Victor's row: the whole conversation, newest on top, like before ──
    reset(); calls.length = 0;
    await page.click(`[data-mail-row="${ids.answer}"]`);
    await waitTop(ids.answer);
    await page.waitForFunction(() => document.querySelectorAll('.mlx-read .thr-msg').length === 3, null, { timeout: 15000 });
    assert.deepEqual((await stack()).map(x => x.id), [ids.answer, ids.reply, ids.root]);
    await page.waitForTimeout(3500);
    assert.equal(state(ids.answer), 't|t', "Victor's message is read, with a receipt, once it is opened");
    await page.screenshot({ path: process.env.SHOT_DIR ? `${process.env.SHOT_DIR}/2-victor-selected.png` : undefined });

    // ── 4. J / K walk the list; the pane follows each pick ──
    reset(); calls.length = 0;
    await page.click(`[data-mail-row="${ids.answer}"]`);
    await waitTop(ids.answer);
    await page.locator('.mlx-read').click({ position: { x: 5, y: 5 } }).catch(() => {});
    await page.keyboard.press('j');   // next row down the list: Hasby's (11:46 under 11:54)
    await waitTop(ids.reply);
    assert.equal(await page.locator(`.mlx-read [data-thr-id="${ids.answer}"]`).count(), 0, 'after J the newer reply is gone again');
    await page.keyboard.press('k');
    await waitTop(ids.answer);
    assert.match(await page.locator('.mlx-pos').innerText(), /\d+ of \d+/);

    // ── 5. a link to Hasby's message (notification / search) opens that message, not the newest ──
    reset(); calls.length = 0;
    await page.goto(`${BASE}/mail?mailId=${ids.reply}`);
    await waitTop(ids.reply);
    assert.equal(await page.locator(`.mlx-read [data-thr-id="${ids.answer}"]`).count(), 0);
    await page.waitForTimeout(3500);
    assert.equal(state(ids.answer), 'f|f', "a deep link to Hasby's message leaves Victor's reply unread");

    // ── 6. phone layout: tapping the row opens the same thing ──
    reset();
    await page.setViewportSize({ width: 390, height: 844 });
    await page.goto(`${BASE}/mail`);
    const skip = page.locator('.m-onboarding header button', { hasText: 'Skip' });
    if (await skip.waitFor({ timeout: 8000 }).then(() => true, () => false)) await skip.click();   // first phone visit shows the welcome sheet
    await page.waitForSelector(`[data-mail-row="${ids.reply}"]`, { timeout: 30000 });
    await page.tap(`[data-mail-row="${ids.reply}"]`).catch(() => page.click(`[data-mail-row="${ids.reply}"]`));
    await waitTop(ids.reply);
    assert.equal(await page.locator(`.mlx-read [data-thr-id="${ids.answer}"]`).count(), 0);
    await page.screenshot({ path: process.env.SHOT_DIR ? `${process.env.SHOT_DIR}/3-phone-hasby.png` : undefined });

    assert.deepEqual(errors, [], 'no page errors');
    console.log('mail-thread-selected: all real-click checks passed');
  } finally {
    await browser.close();
    cleanup();
  }
})().catch(e => { console.error(e); process.exit(1); });
