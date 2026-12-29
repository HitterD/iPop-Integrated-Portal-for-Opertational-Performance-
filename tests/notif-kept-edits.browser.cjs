// "Edits not saved": the banner stays with a Download button, a click opens /notifications on that very notification, and the
// list says until when and from where. Real Chromium on the real Web app; API and hub mocked in the browser.
//
// Start first: dotnet run --project src/IPop.WebHost --urls http://127.0.0.1:5173
// Run: BASE=http://127.0.0.1:5173 node tests/notif-kept-edits.browser.cjs   (needs `playwright`; CHROME=<path>, SHOT_DIR optional)
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const BASE = process.env.BASE || 'http://127.0.0.1:5173', RS = '\x1e', SHOT = process.env.SHOT_DIR;
const sleep = ms => new Promise(r => setTimeout(r, ms));
const until = async (what, fn, timeout = 15000) => { for (const end = Date.now() + timeout; Date.now() < end; await sleep(50)) if (await fn()) return; assert.fail('timed out waiting for ' + what); };
const guid = n => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;
const COPY = '0f8fad5b-d9cb-469f-a165-70867728950e', KEY = 'kept-edit:' + COPY, LINK = '/notifications?open=' + KEY;
const NAME = process.env.LONG ? 'Laporan Rekapitulasi Kebutuhan Suku Cadang dan Jadwal Pemeliharaan Mesin Pengemasan Semester 1 Tahun 2027 (revisi 4).docx' : 'Production plan Q1 2027.docx';
const TITLE = 'Edits not saved: ' + NAME, BODY = 'The file on the NAS is unchanged. Download your copy by 28 Jan.';
const ago = m => new Date(Date.now() - m * 60000).toISOString();

const ROWS = () => [
  { key: 'mail:' + guid(1), category: 'mail', needs: null, latest: { id: guid(11), type: 'mail', eventType: 'mail.new', title: 'Yoga Prasetya', body: 'Room for tomorrow — third floor', at: ago(2), targetUrl: '/mail?mailId=' + guid(1) } },
  { key: KEY, category: 'system', needs: 'download', latest: { id: guid(12), type: 'system', eventType: 'files.edits_kept', title: TITLE, body: BODY, at: ago(11), targetUrl: LINK, needs: 'download', needsUntil: '2027-01-28T03:31:00Z', category: 'system' } },
  { key: 'r:' + guid(13), category: 'system', needs: null, latest: { id: guid(13), type: 'system', eventType: 'system.ops', title: 'Maintenance tonight', body: 'iPop restarts at 22:00', at: ago(50), targetUrl: '/dashboard' } },
];

async function open(browser, { phone = false, dark = false, rows = ROWS(), hidden = [] } = {}) {
  const ctx = await browser.newContext({ viewport: phone ? { width: 390, height: 844 } : { width: 1366, height: 768 }, hasTouch: phone, isMobile: phone,
    timezoneId: 'Asia/Jakarta', serviceWorkers: 'block' });
  await ctx.addInitScript(dark => { localStorage.setItem('ipop.refresh', 'r'); localStorage.setItem('onboarded@0001', '1'); localStorage.setItem('ipop-theme', dark ? 'dark' : 'light'); }, dark);
  const page = await ctx.newPage(), s = { page, ctx, errors: [], calls: [], hub: null, failDownload: false, state: 'available', downloadedAt: null };
  page.setDefaultTimeout(15000);
  page.on('pageerror', e => s.errors.push(e.message));
  page.on('console', m => { if (m.type() === 'error' && /Unhandled|ErrorBoundary/.test(m.text())) s.errors.push(m.text().split('\n')[0]); });
  await page.route(u => !u.href.startsWith(BASE) && /^https?:/.test(u.href), r => r.abort());   // nothing outside this machine
  await page.route(/\/(api|hubs)\//, async r => {
    const u = new URL(r.request().url()), p = u.pathname;
    const json = (body, status = 200) => r.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
    if (p.endsWith('/negotiate')) return json({ negotiateVersion: 1, connectionId: 'c', connectionToken: 't', availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }] });
    if (p === '/api/auth/refresh') return json({ accessToken: 'x.y.z', refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: false });
    if (p === '/api/directory/me') return json({ nik: '0001', name: 'Demo User', department: 'ICT', departmentCode: 'ICT', site: 'HQ', siteCode: 'HQ', email: 'demo@example.test', status: 'online', roles: [] });
    if (p.startsWith('/api/onlyoffice/kept-edits/')) {
      s.calls.push(p);
      if (p.endsWith('/downloaded')) {   // Files settles the notification: "Download by" goes
        s.downloadedAt = new Date().toISOString();
        rows.filter(x => x.key === KEY).forEach(x => { x.needs = null; });
        return r.fulfill({ status: 204, body: '' });
      }
      if (p.endsWith('/download')) return s.failDownload ? json({}, 503) : r.fulfill({ status: 200, body: 'edited text', headers: { 'content-disposition': `attachment; filename*=UTF-8''${encodeURIComponent(NAME).replace(/[()]/g, c => '%' + c.charCodeAt(0).toString(16))}` } });
      return s.state === 'gone' ? json({}, 404) : json({ id: COPY, fileName: NAME, server: 'spj', folder: '/home/Plans', reason: 'account_changed', state: s.state, refusedAt: ago(11),
        expiresAt: '2027-01-28T03:31:00Z', sharedEdit: false, downloadedAt: s.downloadedAt });
    }
    if (p === '/api/me/ui-prefs/notif-card') return json('dismissed');
    const unread = rows.filter(x => !x.latest.isRead);
    if (p === '/api/notifications/v1/groups') return json({ hasMore: false, counts: { unread: unread.length, needs: 1, done: 0, snoozed: 0, byCategory: {}, byTag: {} },
      items: rows.map(x => ({ updateCount: 1, hasMention: false, isDone: false, ...x, at: x.latest.at, unreadCount: x.latest.isRead ? 0 : 1 })) });
    if (p === '/api/notifications/v1/groups/actions') {
      const b = r.request().postDataJSON(); s.calls.push(b.action + ' ' + b.keys.join());
      if (b.action === 'read') rows.filter(x => b.keys.includes(x.key)).forEach(x => x.latest.isRead = true);
      return json({ updated: 1 });
    }
    if (p.startsWith('/api/notifications/v1/groups/')) {
      const key = decodeURIComponent(p.split('/').pop()), hit = [...rows, ...hidden].filter(x => x.key === key);
      return hit.length ? json({ key, total: 1, items: hit.map(x => ({ isRead: false, ...x.latest })) }) : json({}, 404);
    }
    if (p === '/api/notifications/v1/inbox') return json({ items: rows.map(x => ({ source: 'x', priority: 'normal', isRead: false, ...x.latest })), totalCount: rows.length, unreadCount: unread.length, unreadGroups: unread.length, page: 1, pageSize: 6 });
    if (p === '/api/notifications/v1/preferences') return json({ quietHoursEnabled: false, mutedTypes: '', enableNotifications: true, showPreview: true });
    return json({}, 404);
  });
  await page.routeWebSocket(/\/hubs\//, ws => {
    if (new URL(ws.url()).pathname === '/hubs/notification') s.hub = ws;
    ws.onMessage(m => { if (String(m).includes('"protocol"')) ws.send('{}' + RS); });
  });
  s.push = (eventType, title, body, targetUrl, priority, id) => s.hub.send(JSON.stringify({ type: 1, target: 'notificationReceived', arguments: [{ requestId: id, userId: guid(1), status: 'delivered',
    channel: 'signalr', attemptCount: 1, deliveredAt: new Date().toISOString(), title, body, eventType, priority, targetUrl }] }) + RS);
  s.pushKept = (id = guid(12)) => s.push('files.edits_kept', TITLE, BODY, LINK, 'high', id);
  s.shot = async name => { if (SHOT) { await sleep(700); await page.screenshot({ path: `${SHOT}/${name}${phone ? '-phone' : '-desk'}${dark ? '-dark' : ''}${process.env.LONG ? '-long' : ''}.png` }); } };
  s.path = () => { const u = new URL(page.url()); return u.pathname + u.search; };
  s.title = () => page.locator('.notifs-dt-title').innerText();
  s.start = async path => { s.hub = null; await page.goto(BASE + path, { waitUntil: 'domcontentloaded' }); await until('the notification hub', () => s.hub, 60000); await sleep(800); };
  s.end = async () => { assert.deepEqual(s.errors, []); await ctx.close(); };
  return s;
}

const download = '.nb-acts .toast-action';

/// Clicks, and the browser really gets the file with its own name.
async function saves(page, button) {
  const [file] = await Promise.all([page.waitForEvent('download'), page.locator(button).click()]);
  assert.equal(file.suggestedFilename(), NAME);
  assert.equal(require('node:fs').readFileSync(await file.path(), 'utf8'), 'edited text');
}

async function preview(browser, opt) {
  const s = await open(browser, opt), { page } = s, go = '.nf-quick .notifs-acts button', says = t => page.locator('.nf-quick', { hasText: t }).waitFor();
  await s.start(LINK);
  await says('Your NAS account changed before your edits were saved.');
  await says('Available until 28 January 2027');
  await s.shot('preview-ready');
  assert.match(await page.locator('.nf-dt-s').innerText(), /SPJ · \/home\/Plans/);
  s.failDownload = true;
  await page.locator(go).click();
  await says('The download didn’t finish.');
  await s.shot('preview-failed');
  s.failDownload = false;
  await saves(page, go);
  await says('Downloaded. You can download it again until 28 January 2027.');
  await s.shot('preview-done');
  assert.equal(await page.locator('.apple-banner').count(), 0);
  for (const [state, text] of [['saved', 'You opened the document again and it was saved.'], ['expired', 'was available until 28 January 2027 and has been removed'],
    ['missing', 'can’t be found'], ['gone', 'can’t be found'], ['editing', 'The document is still open.']]) {
    s.state = state;
    await s.start(LINK);
    await says(text);
    assert.equal(await page.locator(go).count(), 0, state + ': nothing to download');
    await s.shot('preview-' + state);
  }
  s.state = 'available';
  await s.start('/notifications');
  const row = page.locator(`${opt?.phone ? '.m-nf-sw' : '.notifs-row'}[data-nkey="${KEY}"]`);
  await row.waitFor();
  assert.equal(await row.locator('.nf-need').count(), 0, 'downloaded: no deadline any more');
  assert.equal(await row.locator('.nf-src').innerText(), 'Files');
  await s.end();
}

async function banner(browser, opt) {
  const s = await open(browser, opt), { page } = s;
  await s.start('/files');
  const here = s.path();
  s.pushKept();
  await page.locator(download).waitFor();
  assert.match(await page.locator('.nb-mod').innerText(), /files/i);
  await s.shot('banner');
  await sleep(6500);   // an ordinary banner leaves after 5 s
  assert.equal(await page.locator('.apple-banner').count(), 1, 'the banner stays');
  s.failDownload = true;
  await page.locator(download).click();
  await page.locator('.nb-desc.err').waitFor();
  assert.equal(s.path(), here, 'the button does not open the notification');
  await s.shot('banner-failed');
  s.failDownload = false;
  await saves(page, download);
  await page.getByText('Your copy is downloaded.').waitFor();
  await s.shot('banner-done');
  await page.locator('.apple-banner').waitFor({ state: 'detached', timeout: 8000 });

  s.pushKept();
  await page.locator(download).waitFor();
  await page.locator('.nb-title').click();
  await page.locator('.nf-quick').first().waitFor();
  assert.equal(await s.title(), TITLE);
  assert.equal(s.path(), '/notifications');
  assert.equal(await page.locator('.apple-banner').count(), 0);
  await s.shot('preview');
  if (opt?.phone) {
    await page.goBack();   // the phone's Back leads to the list, not to the preview again
    await page.locator('.m-nf-row').first().waitFor();
    assert.equal(await page.locator('.notifs-v6.m-detail').count(), 0);
    assert.equal(s.path(), '/notifications');
  }
  // Saved meanwhile: the old banner says so, and a second one for the same copy never stands beside it.
  await s.start('/files');
  s.pushKept(guid(21)); s.pushKept(guid(22));
  await page.locator(download).waitFor();
  await sleep(500);
  assert.equal(await page.locator('.apple-banner').count(), 1, 'one banner for one copy');
  s.failDownload = true; s.state = 'saved';
  await page.locator(download).click();
  await page.getByText('Your edits are in the file on the NAS now').waitFor();
  assert.equal(await page.locator(download).count(), 0);
  await s.shot('banner-saved');
  await s.end();
}

async function list(browser, opt) {
  const s = await open(browser, opt), { page } = s, row = opt?.phone ? `.m-nf-sw[data-nkey="${KEY}"]` : `.notifs-row[data-nkey="${KEY}"]`;
  await s.start('/notifications');
  await page.locator(row).waitFor();
  assert.equal((await page.locator(row + ' .nf-need').innerText()).trim(), 'Download by 28 Jan');
  assert.equal(await page.locator(row + ' .nf-src').innerText(), 'Files');
  await s.shot('list');
  if (!opt?.phone) {
    assert.equal(await s.title(), 'Yoga Prasetya');
    await page.locator('.bell-btn').click();
    await page.locator('.apple-notif-row', { hasText: 'Edits not saved' }).waitFor();
    await s.shot('bell');
    await page.locator('.apple-notif-row', { hasText: 'Edits not saved' }).click();   // the page is open already
    await until('the preview', async () => await s.title() === TITLE);
    assert.equal(await page.locator('.notifs-detail [data-a=open]').count(), 0);
    await page.locator('.notifs-row', { hasText: 'Maintenance tonight' }).click();
    assert.equal(await s.title(), 'Maintenance tonight');
    assert.equal(await page.locator('.notifs-detail [data-a=open]').count(), 1, 'other notifications keep Open');
  } else {
    await page.locator(row + ' .sw-fg').click();
    await page.locator('.nf-mfoot').waitFor();
    assert.equal(await page.locator('.nf-mfoot button').count(), 1);
  }
  await s.end();
}

async function links(browser) {
  const all = ROWS(), kept = all.splice(1, 1);
  for (const phone of [false, true]) {
    let s = await open(browser, { phone, rows: ROWS().filter(x => x.key !== KEY), hidden: kept });   // further down the list
    await s.start(LINK);
    await until('the preview', async () => await s.page.locator('.notifs-dt-title').count() && await s.title() === TITLE);
    await sleep(1500);   // the bell's first answer refreshes the list: the row stays open
    assert.equal(await s.title(), TITLE);
    assert.equal(s.path(), '/notifications');
    await s.end();
    s = await open(browser, { phone, rows: ROWS().filter(x => x.key !== KEY) });   // deleted
    await s.start(LINK);
    await s.page.locator(phone ? '.m-nf-row' : '.notifs-row').first().waitFor();
    await until('a clean address', () => s.path() === '/notifications');
    assert.equal(await s.page.locator('.notifs-v6.m-detail').count(), 0);
    if (!phone) assert.equal(await s.title(), 'Yoga Prasetya');
    await s.end();
  }
}

(async () => {
  const browser = await chromium.launch(process.env.CHROME ? { executablePath: process.env.CHROME } : {});
  try {
    const run = async (name, fn) => { if (process.env.ONLY && !name.startsWith(process.env.ONLY)) return; await fn(); console.log('ok - ' + name); };
    const views = SHOT ? [{}, { phone: true }, { dark: true }, { phone: true, dark: true }] : [{}, { phone: true }];
    for (const v of views) await Promise.all([run('banner ' + JSON.stringify(v), () => banner(browser, v)), run('list ' + JSON.stringify(v), () => list(browser, v)), run('preview ' + JSON.stringify(v), () => preview(browser, v))]);
    await run('links', () => links(browser));
  } finally { await browser.close(); }
})().catch(e => { console.error(e); process.exit(1); });
