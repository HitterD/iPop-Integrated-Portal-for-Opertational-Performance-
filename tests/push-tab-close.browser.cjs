// "Keep me signed in" off: closing the tab or the browser is reported, a reload is taken back by the new page, and a frozen
// tab is never reported and is still found by the worker. Real Chrome, real push-lifecycle.js and sw.js, no iPop server.
// A restarted browser is recognised by the missing session cookie.
// Run: NODE_PATH=<dir with playwright> [CHROME=<path>] node tests/push-tab-close.browser.cjs
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const http = require('node:http'), fs = require('node:fs'), path = require('node:path'), os = require('node:os');
const WWW = path.join(__dirname, '../src/IPop.Web/wwwroot');
const wait = ms => new Promise(r => setTimeout(r, ms));
const jwt = f => 'x.' + Buffer.from(JSON.stringify({ sfam: f })).toString('base64url') + '.z';
const got = [];
const server = http.createServer((q, r) => {
  const p = new URL(q.url, 'http://x').pathname;
  if (p === '/api/push/tab') { let b = ''; q.on('data', d => b += d); q.on('end', () => { got.push(JSON.parse(b)); r.end(); }); return; }
  if (p === '/sw.js' || p.startsWith('/js/')) { r.setHeader('content-type', 'text/javascript'); r.end(fs.readFileSync(path.join(WWW, p))); return; }
  r.setHeader('content-type', 'text/html');
  r.end(`<base href="/"><script src="/js/push-lifecycle.js"></script><script>
    const q = new URLSearchParams(location.search); if (q.get('keep') !== '1') sessionStorage.setItem('ipop.refresh', 'r');
    window.iPopNativeAuth = () => ${JSON.stringify('TOKEN')}.replace('TOKEN', q.get('t'));
    navigator.serviceWorker.register('/sw.js'); ipopPush.start({ invokeMethodAsync: async m => { (window.calls ??= []).push(m); } }, location.origin + '/');</script>iPop`);
});
(async () => {
  await new Promise(r => server.listen(0, '127.0.0.1', r));
  const O = `http://127.0.0.1:${server.address().port}`, dir = fs.mkdtempSync(path.join(os.tmpdir(), 'ipop-tab-'));
  const launch = () => chromium.launchPersistentContext(dir, { headless: true, ...(process.env.CHROME ? { executablePath: process.env.CHROME } : { channel: 'chromium' }) });
  let ctx = await launch();
  const open = async (route, f, keep) => { const p = await ctx.newPage(); await p.goto(`${O}${route}?t=${jwt(f)}${keep ? '&keep=1' : ''}`); await p.waitForFunction(() => navigator.serviceWorker.controller); return p; };
  const take = async () => { await wait(1600); return got.splice(0); };
  try {
    const first = await ctx.newPage(); await first.goto(O + '/login?keep=1&t=' + jwt('none'));
    await first.evaluate(() => navigator.serviceWorker.ready); await wait(500); await take();

    await (await open('/chat', 'A')).close({ runBeforeUnload: true });
    assert.deepEqual(await take(), [{ session: 'A', open: false }], 'closing the last iPop tab');
    await (await open('/chat', 'K', true)).close({ runBeforeUnload: true });
    assert.deepEqual(await take(), [], 'Keep me signed in reports nothing');

    const stays = await open('/mail', 'S');
    const cdp = await ctx.newCDPSession(stays);
    const b = await open('/chat', 'B');
    await cdp.send('Page.setWebLifecycleState', { state: 'frozen' });
    assert.deepEqual(await take(), [], 'freezing a tab reports nothing');
    await b.close({ runBeforeUnload: true });
    assert.deepEqual(await take(), [{ session: 'B', open: false }, { session: 'B', open: true }], 'another tab stays, even frozen');
    await cdp.send('Page.setWebLifecycleState', { state: 'active' });
    await stays.waitForFunction(() => (window.calls || []).includes('OnPushRepair'));   // it takes the push over
    got.length = 0;


    // Pushes for a sign-in not heard from for a while, delivered to the real worker.
    const push = async p => {
      const c = await ctx.newCDPSession(p); let id;
      c.on('ServiceWorker.workerRegistrationUpdated', e => { id ??= e.registrations[0]?.registrationId; });
      await c.send('ServiceWorker.enable'); await wait(300);
      await c.send('ServiceWorker.deliverPushMessage', { origin: O, registrationId: id, data: JSON.stringify({ kind: 'notif', tag: 'n', title: 'N', tabCheck: 'report', deliveryId: 'd' }) });
      return take();
    };
    await cdp.send('Page.setWebLifecycleState', { state: 'frozen' });
    assert.deepEqual(await push(first), [{ deliveryId: 'd', open: true, gone: false }], 'a frozen tab is still open');
    const { product } = await first.evaluate(() => ({ product: navigator.userAgent.match(/Chrome\/\S+/)[0] }));

    // Browser restarted (its last seconds may be lost: crash, power cut). Only the profile on disk is left.
    await ctx.close(); await take();
    ctx = await launch();
    const next = await ctx.newPage(); await next.goto(O + '/login?keep=1&t=' + jwt('none')); await next.evaluate(() => navigator.serviceWorker.ready);
    assert.deepEqual(await push(next), [{ deliveryId: 'd', open: false, gone: true }], 'after a browser restart');
    console.log('tab close in a real browser: ok (' + product + ')');
  } finally { await ctx.close().catch(() => {}); server.close(); fs.rmSync(dir, { recursive: true, force: true, maxRetries: 5 }); }
})().catch(e => { console.error(e); process.exit(1); });
