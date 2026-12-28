// A KPI mail pops up without a sound (sound "none"); every other notification still sounds. Real Chromium.
// In-app: the real Web app, API and notification hub mocked in the browser; "heard" = WebAudio really started a buffer.
// Web Push: the real sw.js gets the message over CDP; the shown notification is read back from the browser.
//
// Start first: dotnet run --project src/IPop.WebHost --urls http://127.0.0.1:5173
// Run: BASE=http://127.0.0.1:5173 node tests/mail-kpi-silent.browser.cjs   (needs `playwright`; CHROME=<path>, SHOT_DIR optional)
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const BASE = process.env.BASE || 'http://127.0.0.1:5173', RS = '\x1e';
const sleep = ms => new Promise(r => setTimeout(r, ms));
const until = async (what, fn, timeout = 15000) => { for (const end = Date.now() + timeout; Date.now() < end; await sleep(50)) if (await fn()) return; assert.fail('timed out waiting for ' + what); };
const guid = n => `00000000-0000-4000-8000-${String(n).padStart(12, '0')}`;

async function inApp(browser) {
  const ctx = await browser.newContext({ viewport: { width: 1366, height: 768 }, serviceWorkers: 'block' });
  await ctx.addInitScript(() => {
    localStorage.setItem('ipop.refresh', 'r');
    window.heard = 0;
    const start = AudioBufferSourceNode.prototype.start;
    AudioBufferSourceNode.prototype.start = function (...a) { if (this.buffer?.duration > 0.05) window.heard++; return start.apply(this, a); };
  });
  const page = await ctx.newPage(), errors = [];
  let hub = null, n = 100;
  page.on('pageerror', e => errors.push(e.message));
  await page.route(/\/(api|hubs)\//, r => {
    const p = new URL(r.request().url()).pathname;
    const json = (body, status = 200) => r.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
    if (p.endsWith('/negotiate')) return json({ negotiateVersion: 1, connectionId: 'c', connectionToken: 't', availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }] });
    if (p === '/api/auth/refresh') return json({ accessToken: 'x.y.z', refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: false });
    if (p === '/api/directory/me') return json({ nik: '0001', name: 'Demo User', department: 'ICT', departmentCode: 'ICT', site: 'HQ', siteCode: 'HQ', email: 'demo@example.test', status: 'online', roles: [] });
    if (p === '/api/me/permissions') return json(['mail.read']);
    return json({}, 404);
  });
  await page.routeWebSocket(/\/hubs\//, ws => {
    if (new URL(ws.url()).pathname === '/hubs/notification') hub = ws;
    ws.onMessage(m => { if (String(m).includes('"protocol"')) ws.send('{}' + RS); });
  });
  await page.goto(BASE + '/settings', { waitUntil: 'domcontentloaded' });
  await until('the notification hub', () => hub, 60000);
  await sleep(1500);
  await page.mouse.click(700, 760);   // browsers play sound only after a real click
  const deliver = async (title, sound) => {
    const before = await page.evaluate(() => window.heard);
    hub.send(JSON.stringify({ type: 1, target: 'notificationReceived', arguments: [{ requestId: guid(n++), userId: guid(1), status: 'delivered', channel: 'signalr', attemptCount: 1,
      deliveredAt: new Date().toISOString(), title, body: 'October report', eventType: 'mail.new', priority: 'normal', targetUrl: '/mail?mailId=' + guid(5), sound }] }) + RS);
    await page.getByText(title).locator('visible=true').first().waitFor();
    if (process.env.SHOT_DIR) await page.screenshot({ path: `${process.env.SHOT_DIR}/${title}.png` });
    await sleep(2500);   // the first sound may wait 1 s for the Notifier check
    return await page.evaluate(() => window.heard) - before;
  };
  assert.equal(await deliver('Plain mail', undefined), 1, 'an untagged mail sounds');
  assert.equal(await deliver('KPI mail', 'none'), 0, 'a KPI mail is silent');
  assert.equal(await deliver('SIGN mail', 'normal'), 1, 'a SIGN mail sounds');
  assert.deepEqual(errors, []);
  await ctx.close();
}

async function webPush(browser) {
  const ctx = await browser.newContext();
  await ctx.grantPermissions(['notifications'], { origin: BASE });
  const page = await ctx.newPage();
  await page.goto(BASE + '/login');
  await page.evaluate(() => navigator.serviceWorker.register('/sw.js').then(() => navigator.serviceWorker.ready).then(() => 0));
  const cdp = await ctx.newCDPSession(page); let id;
  cdp.on('ServiceWorker.workerRegistrationUpdated', e => { id ??= e.registrations[0]?.registrationId; });
  await cdp.send('ServiceWorker.enable');
  await until('the service worker', () => id);
  await cdp.send('Emulation.setFocusEmulationEnabled', { enabled: false });
  await (await ctx.newPage()).bringToFront();   // iPop is in the background
  const push = async (tag, sound) => {
    await cdp.send('ServiceWorker.deliverPushMessage', { origin: BASE, registrationId: id, data: JSON.stringify({ kind: 'notif', tag, title: tag, body: 'October report', url: '/mail', sound }) });
    let shown;
    await until('notification ' + tag, async () => shown = await page.evaluate(async t => { const [x] = await (await navigator.serviceWorker.ready).getNotifications({ tag: t }); return x && { silent: x.silent, vibrate: [...(x.vibrate || [])] }; }, tag));
    return shown;
  };
  assert.deepEqual(await push('plain'), { silent: false, vibrate: [200, 100, 200] });
  assert.deepEqual(await push('kpi', 'none'), { silent: true, vibrate: [] });
  assert.deepEqual(await push('sign', 'normal'), { silent: false, vibrate: [200, 100, 200] });
  await ctx.close();
}

(async () => {
  const browser = await chromium.launch(process.env.CHROME ? { executablePath: process.env.CHROME } : { channel: 'chromium' });
  try { await inApp(browser); console.log('in-app pop-up: ok'); await webPush(browser); console.log('web push: ok'); }
  finally { await browser.close(); }
})().catch(e => { console.error(e); process.exit(1); });
