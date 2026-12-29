// A meeting ring (Web Push kind "meeting-ring") in a real browser: the real sw.js gets the push over CDP, the shown notification is
// read back, and its click is given to the real worker with the real notification (a browser under test has no Windows toast to press).
// Run: NODE_PATH=<dir with playwright> [CHROME=<path>] node tests/push-meeting-ring.browser.cjs
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const http = require('node:http'), fs = require('node:fs'), path = require('node:path');
const WWW = path.join(__dirname, '../src/IPop.Web/wwwroot');
const wait = ms => new Promise(r => setTimeout(r, ms));
const got = [];
const server = http.createServer((q, r) => {
  const p = new URL(q.url, 'http://x').pathname;
  if (p.startsWith('/api/')) { let b = ''; q.on('data', d => b += d); q.on('end', () => { got.push([q.method, q.url, JSON.parse(b || 'null')]); r.writeHead(204).end(); }); return; }
  if (p === '/sw.js' || p.startsWith('/js/')) { r.setHeader('content-type', 'text/javascript'); r.end(fs.readFileSync(path.join(WWW, p))); return; }
  r.setHeader('content-type', 'text/html');
  r.end(`<base href="/"><script>window.opened = []; navigator.serviceWorker.addEventListener('message', e => { if (e.data?.type === 'ipop-open') opened.push(e.data.url); });</script>iPop`);
});
(async () => {
  await new Promise(r => server.listen(0, '127.0.0.1', r));
  const O = `http://127.0.0.1:${server.address().port}`;
  const browser = await chromium.launch(process.env.CHROME ? { executablePath: process.env.CHROME } : { channel: 'chromium' });
  try {
    const ctx = await browser.newContext();
    await ctx.grantPermissions(['notifications'], { origin: O });
    const page = await ctx.newPage();
    await page.goto(O + '/dashboard');
    await page.evaluate(() => navigator.serviceWorker.register('/sw.js').then(() => navigator.serviceWorker.ready).then(() => 0));
    const sw = ctx.serviceWorkers()[0] ?? await ctx.waitForEvent('serviceworker');
    const cdp = await ctx.newCDPSession(page); let id;
    cdp.on('ServiceWorker.workerRegistrationUpdated', e => { id ??= e.registrations[0]?.registrationId; });
    await cdp.send('ServiceWorker.enable'); await wait(300);
    const push = async d => { await cdp.send('ServiceWorker.deliverPushMessage', { origin: O, registrationId: id, data: JSON.stringify(d) }); await wait(400); };
    const shown = () => page.evaluate(async () => (await (await navigator.serviceWorker.ready).getNotifications()).map(n =>
      ({ title: n.title, body: n.body, tag: n.tag, sticky: n.requireInteraction, silent: n.silent, actions: n.actions.map(a => a.title), url: n.data.url })));
    const click = async action => {
      await sw.evaluate(async a => {
        const [n] = await self.registration.getNotifications();
        self.dispatchEvent(new NotificationEvent('notificationclick', { notification: n, action: n.actions.find(x => x.title === a)?.action ?? '' }));
      }, action);
      await wait(800);
    };
    const url = '/calls?tab=scheduled&meeting=0f0f0f0f-0000-4000-8000-000000000001&join=1';
    const ring = { kind: 'meeting-ring', title: 'Yudi invites you to a meeting', body: 'Robusta sync · Robusta', tag: 'meeting:0f0f', url, requireInteraction: true, actionToken: 'tok', apiBase: O };

    // iPop in front: the page's own card rings, no toast.
    await page.bringToFront(); await push(ring);
    assert.deepEqual(await shown(), [], 'iPop in front');

    await cdp.send('Emulation.setFocusEmulationEnabled', { enabled: false });
    await (await ctx.newPage()).bringToFront();   // iPop in the background
    await push(ring);
    assert.deepEqual(await shown(), [{ title: ring.title, body: ring.body, tag: ring.tag, sticky: true, silent: false, actions: ['Join', 'Decline'], url }]);
    await push(ring);
    assert.equal((await shown()).length, 1, 'the same meeting never shows two');

    await push({ kind: 'notif', tag: 'notif:1', title: 'Meeting invite', url: '/calls' });
    await push({ kind: 'close', tag: ring.tag });
    assert.deepEqual((await shown()).map(n => [n.title, n.actions]), [['Meeting invite', []]], 'the close takes only the ring');
    await push({ kind: 'close', tag: 'notif:1' });

    await push(ring); await click('Decline');
    assert.deepEqual(got.splice(0), [['POST', '/api/push/meeting-ring-action', { token: 'tok', action: 'decline' }]]);
    assert.deepEqual([await shown(), await page.evaluate(() => opened)], [[], []], 'Decline opens nothing');

    for (const how of ['Join', 'the toast itself']) {
      await push(ring); await click(how);
      assert.deepEqual([await shown(), await page.evaluate(() => opened.splice(0))], [[], [url]], how);
    }
    await push({ ...ring, url: 'https://evil.test/x' }); await click('Join');
    assert.ok((await page.evaluate(() => opened.splice(0))).every(u => u.startsWith('/')), 'only a page inside iPop');

    await push({ kind: 'call', tag: 'call:1', title: 'Call', callId: 'c1', requireInteraction: true, actionToken: 't2', apiBase: O });
    assert.deepEqual((await shown())[0].actions, ['Answer', 'Decline'], 'a call is unchanged');
    await click('Decline');
    assert.deepEqual(got.splice(0), [['POST', '/api/push/call-action', { token: 't2', action: 'decline' }]]);
    console.log('meeting ring in a real browser: ok (' + browser.version() + ')');
  } finally { await browser.close(); server.close(); }
})().catch(e => { console.error(e); process.exit(1); });
