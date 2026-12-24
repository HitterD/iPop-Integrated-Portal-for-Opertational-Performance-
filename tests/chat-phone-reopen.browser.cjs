// Coming back to the list and opening the SAME chat again, in real Chromium with real taps, clicks and the browser's Back.
// Same setup as chat-edit.browser.cjs: the Blazor app from IPop.WebHost, its ApiBase pointed at tests/IPop.ChatApiHost (real REST
// and SignalR over seeded SQLite); only sign-in and the shell's unrelated modules are stubbed, nothing leaves the loopback.
// Run: BASE=http://127.0.0.1:5173 CHAT_API=http://127.0.0.1:5295 node tests/chat-phone-reopen.browser.cjs   (CHROME=<path>, ONLY=<text> optional)
const { chromium } = require('playwright');
const assert = require('node:assert/strict');

const BASE = process.env.BASE || 'http://127.0.0.1:5173';
const API = process.env.CHAT_API;
if (!API) { console.error('CHAT_API is not set (start tests/IPop.ChatApiHost and pass its URL)'); process.exit(2); }
const TIMES = 5;   // the first open and four returns
const NAME = 'Ratna Wulandari';

(async () => {
  const users = await (await fetch(API + '/__test/users')).json();
  const seed = await (await fetch(API + '/__test/seed')).json();
  const ME = users.find(u => u.nik === 'ME-1');
  const browser = await chromium.launch(process.env.CHROME ? { executablePath: process.env.CHROME } : {});
  const errors = [], sessions = [], failed = [];

  const open = async ({ phone = true } = {}) => {
    const ctx = await browser.newContext({ viewport: phone ? { width: 390, height: 844 } : { width: 1440, height: 900 }, serviceWorkers: 'block', hasTouch: phone, isMobile: phone });
    await ctx.addInitScript(nik => { try { localStorage.setItem('ipop.refresh', 'r'); localStorage.setItem('onboarded@' + nik, '1'); } catch {} }, ME.nik);
    const page = await ctx.newPage();
    page.on('pageerror', e => errors.push(e.message));
    page.on('console', m => { if (m.type() === 'error' && /Unhandled exception/i.test(m.text())) errors.push(m.text().slice(0, 400)); });
    const me = { nik: ME.nik, name: ME.name, position: null, department: 'ICT', departmentCode: 'ICT', site: 'HQ', siteCode: 'HQ', manager: null, email: ME.email,
      extension: null, location: null, status: 'online', roles: ['Employee'], userId: ME.id };
    await page.route(/\/appsettings[^/]*\.json/, r => r.fulfill({ contentType: 'application/json', body: JSON.stringify({ ApiBase: API }) }));
    await page.route(API + '/**', async r => {
      const req = r.request(), p = new URL(req.url()).pathname;
      const json = body => r.fulfill({ status: 200, contentType: 'application/json', headers: { 'access-control-allow-origin': '*' }, body: JSON.stringify(body) });
      if (req.method() === 'OPTIONS') return r.fallback();
      if (p === '/api/auth/refresh') return json({ accessToken: 'test.' + ME.nik, refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: false });
      if (p === '/api/directory/me') return json(me);
      if (p === '/api/me/ui-prefs/notif-card') return json('dismissed');
      if (p === '/api/me/permissions') return json(['chat.read', 'chat.write', 'chat.send', 'hub.use', 'directory.read']);
      if (p.startsWith('/hubs/') || p.startsWith('/api/chat') || p.startsWith('/api/presence/') || p.startsWith('/api/photos')) return r.continue();
      if (/^\/api\/(notifications|badges|calls|mail|calendar|directory|news|tickets|hub|search|projects|notes)/.test(p)) return json(p.includes('badge') || p.endsWith('/unread') ? { count: 0 } : []);
      return r.fulfill({ status: 404, contentType: 'application/json', headers: { 'access-control-allow-origin': '*' }, body: '{}' });
    });
    const s = { page, ctx };
    sessions.push(s);
    return s;
  };

  const run = async (name, fn) => {
    if (process.env.ONLY && !name.includes(process.env.ONLY)) return;
    const before = sessions.length;
    try { await fn(); console.log('ok  ', name); }
    catch (e) { failed.push(name); console.log('FAIL', name, '\n    ', e.message.split('\n').slice(0, 8).join('\n     ')); }
    for (const s of sessions.splice(before)) { await s.page.unrouteAll({ behavior: 'ignoreErrors' }).catch(() => {}); await s.ctx.close(); }
  };

  const eventually = async (fn, what, ms = 8000) => { const end = Date.now() + ms; let last; for (;;) { try { if (await fn()) return; } catch (e) { last = e; } if (Date.now() > end) assert.fail(`${what}${last ? ': ' + last.message : ''}`); await new Promise(r => setTimeout(r, 100)); } };
  const dismissTour = (s, ms = 4000) => s.page.locator('.tut-x').click({ timeout: ms }).catch(() => {});   // the tour card covers the pane
  const openChat = async (s, p = '/chat') => {
    await s.page.goto(BASE + p);
    await s.page.waitForSelector('.room-item', { state: 'attached', timeout: 90000 });
    await s.page.waitForSelector('.offline-banner', { state: 'detached', timeout: 30000 });
    await dismissTour(s);
  };
  const path = s => new URL(s.page.url()).pathname;
  const onPhoneDetail = s => s.page.locator('.chat-area.m-detail').count();
  const isOpen = async (s, what) => {
    await eventually(async () => path(s) === `/chat/${seed.dmRoomId}`
      && await s.page.locator(`.conv-header .header-name:has-text("${NAME}")`).isVisible()
      && await s.page.locator('.composer textarea.input-wrap').first().isVisible()
      && await s.page.locator('.messages > .msg').count() > 0, `${what}: the chat did not open (at ${path(s)})`);
    await look(s);
  };
  const isList = async (s, what) => {
    await eventually(async () => path(s) === '/chat' && await onPhoneDetail(s) === 0 && await s.page.locator('.room-item').first().isVisible(), `${what}: not back on the list (at ${path(s)})`);
  };
  // The reader looks at the chat before leaving: its history paints from cache while the room is still being opened.
  const look = s => s.page.waitForTimeout(1000);
  const tapChat = s => s.page.locator(`.room-item:has-text("${NAME}")`).tap();
  const chevron = s => s.page.locator('.conv-header .m-back').tap();
  const followLink = s => s.page.evaluate(url => Blazor.navigateTo(url), `/chat/${seed.dmRoomId}`);   // what a tapped notification or card does

  for (const [how, back] of [['the on-screen back button', chevron], ["the browser's Back", s => s.page.goBack()]]) {
    await run(`Phone: the same chat reopens every time after ${how}`, async () => {
      const s = await open(); await openChat(s);
      for (let i = 1; i <= TIMES; i++) {
        await tapChat(s); await isOpen(s, `open ${i}`);
        await dismissTour(s, 300);
        await back(s); await isList(s, `back ${i}`);
      }
    });

    await run(`Phone: a chat opened from a notification or link reopens after ${how}`, async () => {
      const s = await open(); await openChat(s);
      for (let i = 1; i <= TIMES; i++) {
        await followLink(s); await isOpen(s, `link ${i}`);
        await dismissTour(s, 300);
        await back(s); await isList(s, `back ${i}`);
        await tapChat(s); await isOpen(s, `tap after link ${i}`);
        await back(s); await isList(s, `back after tap ${i}`);
      }
    });
  }

  await run('Phone: a cold direct link, back, then the same chat again and again', async () => {
    const s = await open(); await openChat(s, `/chat/${seed.dmRoomId}`);
    await isOpen(s, 'cold link');
    await chevron(s); await isList(s, 'back from the cold link');
    for (let i = 1; i <= TIMES; i++) {
      await tapChat(s); await isOpen(s, `open ${i}`);
      await dismissTour(s, 300);
      await chevron(s); await isList(s, `back ${i}`);
    }
  });

  await run('Phone: "Discard changes?" still asks on both Backs, and the chat reopens after it', async () => {
    const s = await open(); await openChat(s);
    const tag = 're-' + Math.random().toString(36).slice(2, 7);
    const box = s.page.locator('.composer textarea.input-wrap').first();
    const ask = s.page.locator('.ask-card');
    await tapChat(s); await isOpen(s, 'first open');
    await dismissTour(s, 6000);
    await box.click(); await s.page.keyboard.type(tag); await s.page.keyboard.press('Enter');
    await s.page.locator('.messages > .msg', { hasText: tag }).locator('.bmeta:not(.ghost) .msg-status:not(.pending)').waitFor({ timeout: 30000 });
    for (let i = 1; i <= 4; i++) {
      const back = i % 2 ? () => chevron(s) : () => s.page.goBack();
      await box.click(); await s.page.keyboard.press('ArrowUp'); await s.page.locator('.edit-bar').waitFor();
      await s.page.keyboard.type(' x');
      await back(); await ask.waitFor();
      await s.page.locator('.ask-card button:has-text("Keep editing")').tap(); await ask.waitFor({ state: 'detached' });
      await isOpen(s, `keep editing ${i}`);
      assert.equal(await box.inputValue(), `${tag} x`, 'the text is kept');
      await back(); await ask.waitFor();
      await s.page.locator('.ask-card button:has-text("Discard")').tap();
      await isList(s, `discard ${i}`);
      await tapChat(s); await isOpen(s, `reopen after discard ${i}`);
      assert.equal(await s.page.locator('.edit-bar').count(), 0, 'not in edit mode');
    }
  });

  await run('Desktop: after the sidebar Chat link and Escape, the same chat opens again', async () => {
    const s = await open({ phone: false }); await openChat(s);
    const row = s.page.locator(`.room-item:has-text("${NAME}")`);
    for (let i = 1; i <= TIMES; i++) {
      await row.click(); await isOpen(s, `open ${i}`);
      await dismissTour(s, 300);
      await s.page.locator('a[href="/chat"]:visible').first().click();          // the room stays on screen at /chat
      await eventually(() => path(s) === '/chat', `sidebar ${i}`);
      // Escape peels one layer at a time (a tooltip may be on top); the page takes one per 200 ms.
      for (let n = 0; n < 3 && !await s.page.locator('.chat-empty').isVisible(); n++) { await s.page.keyboard.press('Escape'); await s.page.waitForTimeout(500); }
      assert.ok(await s.page.locator('.chat-empty').isVisible(), `escape ${i}: the conversation did not close`);
    }
  });

  await browser.close();
  if (errors.length) console.log('page errors:\n  ' + errors.join('\n  '));
  console.log(failed.length ? `${failed.length} failed` : 'all passed');
  process.exit(failed.length || errors.length ? 1 : 0);
})();
