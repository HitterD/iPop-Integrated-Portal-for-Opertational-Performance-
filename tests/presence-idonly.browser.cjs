// Presence without NIK for non-admins (item 261, NIK step D), in real Chromium with real clicks.
// The Blazor app is served by IPop.WebHost; its ApiBase points at tests/IPop.ChatApiHost, so /hubs/app, /api/presence/* and the
// chat REST are the REAL ones over a seeded SQLite database. Only sign-in and unrelated modules are stubbed in the browser.
// Proves: an ordinary user's tab connects with /hubs/app?idOnly=1, its presence dots still move live (presenceChangedById), and no
// /hubs/app frame it receives is a legacy presenceChanged or carries anybody's NIK; an admin tab still gets presenceChanged(nik, ..).
// Start first: dotnet run --project tests/IPop.ChatApiHost -- http://127.0.0.1:5295 ; dotnet run --project src/IPop.WebHost --urls http://127.0.0.1:5173
// Run: BASE=http://127.0.0.1:5173 CHAT_API=http://127.0.0.1:5295 node tests/presence-idonly.browser.cjs   (CHROME=<path> optional)
const { chromium } = require('playwright');
const assert = require('node:assert/strict');

const BASE = process.env.BASE || 'http://127.0.0.1:5173';
const sleep = ms => new Promise(r => setTimeout(r, ms));
// Waits for a condition on the wire instead of a fixed time; fails with `what` when it never comes true.
const until = async (what, fn, timeout = 15000) => { for (const end = Date.now() + timeout; Date.now() < end; await sleep(50)) if (fn()) return; assert.fail(`timed out waiting for ${what}`); };
// A page closing under a request that a route handler is still answering is not a test failure (that is how the test ends),
// but any other error is. Playwright rethrows a handler's rejection as an unhandled one, which killed node after every assertion had passed.
const closed = e => /Target page, context or browser has been closed|Target closed|has been closed/i.test(String(e && e.message));
const API = process.env.CHAT_API;
if (!API) { console.error('CHAT_API is not set (start tests/IPop.ChatApiHost and pass its URL)'); process.exit(2); }

(async () => {
  const users = await (await fetch(API + '/__test/users')).json();
  const U = nik => users.find(u => u.nik === nik);
  const ME = U('ME-1'), ADMIN = U('ADM-1'), RATNA = U('19-0100');
  assert.ok(ME && ADMIN && RATNA, 'seed has everybody');

  const browser = await chromium.launch(process.env.CHROME ? { executablePath: process.env.CHROME } : {});
  const errors = [];
  const open = async (user) => {
    const ctx = await browser.newContext({ viewport: { width: 1440, height: 900 }, serviceWorkers: 'block' });
    await ctx.addInitScript(() => { try { localStorage.setItem('ipop-theme', 'light'); localStorage.setItem('ipop.refresh', 'r'); } catch {} });
    const page = await ctx.newPage();
    const wire = { rest: [], frames: [], sockets: [], inflight: new Set() };
    page.on('pageerror', e => errors.push(`${user.nik}: ${e.message}`));
    const admin = user.nik === 'ADM-1';
    const me = { nik: user.nik, name: user.name, position: null, department: 'ICT', departmentCode: 'ICT', site: 'HQ', siteCode: 'HQ', manager: null, email: user.email,
      extension: null, location: null, status: 'online', roles: admin ? ['Admin'] : ['Employee'], userId: user.id };
    await page.route(/\/appsettings[^/]*\.json/, r => r.fulfill({ contentType: 'application/json', body: JSON.stringify({ ApiBase: API }) }));
    const handle = async r => {
      const req = r.request(), p = new URL(req.url()).pathname;
      const json = (body, status = 200) => r.fulfill({ status, contentType: 'application/json', headers: { 'access-control-allow-origin': '*' }, body: JSON.stringify(body) });
      if (req.method() === 'OPTIONS') return r.fallback();
      if (p === '/api/auth/refresh') return json({ accessToken: 'test.' + user.nik, refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: false });
      if (p === '/api/directory/me') return json(me);
      if (p === '/api/me/permissions') return json(['chat.read', 'chat.write', 'directory.read']);
      if (p.startsWith('/hubs/')) return r.continue();
      if (p.startsWith('/api/chat/') || p.startsWith('/api/presence/') || p.startsWith('/api/photos')) {
        const resp = await r.fetch();
        wire.rest.push({ path: p, body: resp.headers()['content-type']?.includes('json') ? await resp.text() : '' });
        return r.fulfill({ response: resp });
      }
      if (/^\/api\/(notifications|badges|calls|mail|calendar|directory|news|tickets|hub|search|projects|notes)/.test(p)) return json(p.includes('badge') || p.endsWith('/unread') ? { count: 0 } : []);
      return r.fulfill({ status: 404, contentType: 'application/json', headers: { 'access-control-allow-origin': '*' }, body: '{}' });
    };
    await page.route(API + '/**', r => {
      const run = handle(r).catch(e => { if (!closed(e)) errors.push(`${user.nik}: route ${r.request().url()}: ${e.message}`); });
      wire.inflight.add(run); run.finally(() => wire.inflight.delete(run));
      return run;
    });
    await page.routeWebSocket(/\/hubs\//, ws => {
      const hub = new URL(ws.url()).pathname;
      wire.sockets.push(ws.url());
      const server = ws.connectToServer();
      ws.onMessage(m => server.send(m));
      server.onMessage(m => { if (typeof m === 'string') wire.frames.push({ hub, data: m }); ws.send(m); });
      ws.onClose((c, r) => server.close({ code: c, reason: r }));
      server.onClose((c, r) => ws.close({ code: c, reason: r }));
    });
    await page.goto(BASE + '/chat');
    await page.waitForSelector('.compose-btn', { timeout: 90000 });
    await page.click('.tut-x', { timeout: 3000 }).catch(() => {});
    return { user, page, ctx, wire };
  };
  const appFrames = s => s.wire.frames.filter(f => f.hub === '/hubs/app').map(f => f.data).join('').split('\x1e').filter(Boolean);
  const targets = (s, ev) => appFrames(s).filter(f => f.includes(`"target":"${ev}"`));
  const dot = '.room-item:has-text("Ratna Wulandari") .presence-dot';

  const a = await open(ME), adm = await open(ADMIN);
  const r = await open(RATNA);                                        // her app beats on start: on (whatever it was before)
  await a.page.waitForSelector(`${dot}.on`, { timeout: 30000 });
  // A guaranteed change, whatever an earlier test left behind: Ratna turns Busy, then back. The ordinary tab follows live.
  const status = st => fetch(API + '/api/presence/status', { method: 'POST', headers: { authorization: 'Bearer test.' + RATNA.nik, 'content-type': 'application/json' },
    body: JSON.stringify({ status: st, duration: null }) }).then(x => assert.equal(x.status, 200, 'POST /api/presence/status'));
  await status('busy');
  await a.page.waitForSelector(`${dot}.busy`, { timeout: 15000 });
  await status(null);
  await a.page.waitForSelector(`${dot}.on`, { timeout: 15000 });
  await a.page.click('.room-item:has-text("Ratna Wulandari")');        // the open conversation header follows too
  await a.page.waitForSelector('.conv-header .status-badge.on, .conv-header .status-dot.on', { timeout: 15000 });
  await until('the admin tab to receive presenceChanged', () => targets(adm, 'presenceChanged').some(f => f.includes(RATNA.nik)));

  // Ordinary user: marked hub URL, the server's switch says id-only, the dot moved on presenceChangedById, and no NIK on /hubs/app.
  assert.ok(a.wire.sockets.some(u => u.includes('/hubs/app') && /[?&]idOnly=1(&|$)/.test(u)), `/hubs/app?idOnly=1 (saw ${a.wire.sockets.join(', ')})`);
  assert.deepEqual(a.wire.rest.filter(x => x.path === '/api/presence/config').map(x => JSON.parse(x.body)), [{ idOnly: true }], 'GET /api/presence/config once: idOnly true');
  assert.ok(targets(a, 'presenceChangedById').some(f => f.includes(RATNA.id)), 'the ordinary tab got presenceChangedById for Ratna');
  assert.deepEqual(targets(a, 'presenceChanged'), [], 'the ordinary tab never got the legacy presenceChanged');
  const foreign = users.filter(u => u.nik !== ME.nik).map(u => u.nik);
  for (const f of appFrames(a)) for (const nik of foreign) assert.ok(!f.includes(nik), `NIK ${nik} in a /hubs/app frame: ${f.slice(0, 200)}`);
  assert.ok(appFrames(a).length > 2, 'the audit saw /hubs/app traffic');

  // Admin: still gets the legacy event with the NIK (NIK is for admins).
  assert.ok(targets(adm, 'presenceChanged').some(f => f.includes(RATNA.nik)), 'the admin tab still got presenceChanged(nik, ..)');

  assert.deepEqual(errors, [], 'no page errors');
  // Shut down in the order that leaves nothing in flight: let the pending REST answers finish (the open conversation fires pins/messages
  // requests the test does not care about), drop the routes (ignoring handlers still running), then close the sockets and the contexts.
  for (const s of [a, adm, r]) await until('in-flight requests to settle', () => s.wire.inflight.size === 0, 5000).catch(() => {});   // best effort: unrouteAll below is the guarantee
  for (const s of [a, adm, r]) await s.page.unrouteAll({ behavior: 'ignoreErrors' });
  for (const s of [a, adm, r]) await s.ctx.close();
  await browser.close();
  assert.deepEqual(errors, [], 'no route errors while closing');
  console.log('ok   presence: ordinary tab live by user id with no NIK on /hubs/app; admin keeps the legacy event');
})().catch(e => { console.error('FAIL', e.message); process.exit(1); });
// A route handler that rejects after the page is gone must never be what ends the process; real failures are collected in `errors` above.
process.on('unhandledRejection', e => { if (closed(e)) return; console.error('FAIL (unhandled)', e && e.message); process.exit(1); });
