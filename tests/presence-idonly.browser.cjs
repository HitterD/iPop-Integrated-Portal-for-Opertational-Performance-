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
    const wire = { rest: [], frames: [], sockets: [] };
    page.on('pageerror', e => errors.push(`${user.nik}: ${e.message}`));
    const admin = user.nik === 'ADM-1';
    const me = { nik: user.nik, name: user.name, position: null, department: 'ICT', departmentCode: 'ICT', site: 'HQ', siteCode: 'HQ', manager: null, email: user.email,
      extension: null, location: null, status: 'online', roles: admin ? ['Admin'] : ['Employee'], userId: user.id };
    await page.route(/\/appsettings[^/]*\.json/, r => r.fulfill({ contentType: 'application/json', body: JSON.stringify({ ApiBase: API }) }));
    await page.route(API + '/**', async r => {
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
  for (let i = 0; i < 100 && !targets(adm, 'presenceChanged').length; i++) await adm.page.waitForTimeout(100);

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
  // Heartbeats may still be in a route callback: drop the routes first, or route.fetch throws on a closed context
  // after every assertion has passed (CI flake on main and PR runs, 2026-12-18).
  for (const s of [a, adm, r]) { await s.page.unrouteAll({ behavior: 'ignoreErrors' }); await s.ctx.close(); }
  await browser.close();
  console.log('ok   presence: ordinary tab live by user id with no NIK on /hubs/app; admin keeps the legacy event');
})().catch(e => { console.error('FAIL', e.message); process.exit(1); });
