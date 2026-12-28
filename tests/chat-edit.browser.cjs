// Editing a message in the composer, and the pane with no conversation (BIGIS 537), in real Chromium with real keys and clicks.
// The Blazor app is served by IPop.WebHost; its ApiBase is pointed at tests/IPop.ChatApiHost, so REST and the SignalR hubs are the
// real ones over a seeded SQLite database. Only sign-in and the shell's unrelated modules are stubbed; nothing leaves the loopback.
// Start first: dotnet run --project tests/IPop.ChatApiHost -- http://127.0.0.1:5295 ; dotnet run --project src/IPop.WebHost --urls http://127.0.0.1:5173
// Run: BASE=http://127.0.0.1:5173 CHAT_API=http://127.0.0.1:5295 node tests/chat-edit.browser.cjs   (CHROME=<path>, OUT=<screenshot dir>, ONLY=<text> optional)
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const BASE = process.env.BASE || 'http://127.0.0.1:5173';
const API = process.env.CHAT_API;
if (!API) { console.error('CHAT_API is not set (start tests/IPop.ChatApiHost and pass its URL)'); process.exit(2); }
const OUT = process.env.OUT;
if (OUT) fs.mkdirSync(OUT, { recursive: true });
const IMG = name => path.join(__dirname, '../src/IPop.Web/wwwroot/img/brand', name);   // real image files

(async () => {
  const users = await (await fetch(API + '/__test/users')).json();
  const seed = await (await fetch(API + '/__test/seed')).json();
  const U = nik => users.find(u => u.nik === nik);
  const ME = U('ME-1'), RATNA = U('19-0100');
  const api = (user, method, url, body) => fetch(API + url, { method, headers: { authorization: 'Bearer test.' + user.nik, 'content-type': 'application/json' }, body: body && JSON.stringify(body) });
  const post = async (user, room, content, type) => {
    const r = await api(user, 'POST', `/api/chat/rooms/${room}/messages`, { content, type, idempotencyKey: crypto.randomUUID() });
    assert.ok(r.ok, `seed message ${content}: ${r.status}`);
    return (await r.json()).message;
  };

  const browser = await chromium.launch(process.env.CHROME ? { executablePath: process.env.CHROME } : {});
  const errors = [], sessions = [], failed = [];

  const open = async (user, { width = 1440, height = 900, theme = 'light', phone = false } = {}) => {
    const ctx = await browser.newContext({ viewport: { width, height }, serviceWorkers: 'block', hasTouch: phone, isMobile: phone });
    // The phone's first-visit sheets (welcome, notifications) are answered already.
    await ctx.addInitScript(([t, nik]) => { try { localStorage.setItem('ipop-theme', t); localStorage.setItem('ipop.refresh', 'r'); localStorage.setItem('onboarded@' + nik, '1'); } catch {} }, [theme, user.nik]);
    const page = await ctx.newPage();
    page.on('pageerror', e => errors.push(`${user.nik}: ${e.message}`));
    page.on('console', m => { if (m.type() === 'error' && /Unhandled exception/i.test(m.text())) errors.push(`${user.nik}: ${m.text().slice(0, 400)}`); });
    const me = { nik: user.nik, name: user.name, position: null, department: 'ICT', departmentCode: 'ICT', site: 'HQ', siteCode: 'HQ', manager: null, email: user.email,
      extension: null, location: null, status: 'online', roles: ['Employee'], userId: user.id };
    const s = { user, page, ctx, puts: [], failPut: 0 };
    await page.route(/\/appsettings[^/]*\.json/, r => r.fulfill({ contentType: 'application/json', body: JSON.stringify({ ApiBase: API }) }));
    await page.route(API + '/**', async r => {
      const req = r.request(), p = new URL(req.url()).pathname;
      const json = (body, status = 200) => r.fulfill({ status, contentType: 'application/json', headers: { 'access-control-allow-origin': '*' }, body: JSON.stringify(body) });
      if (req.method() === 'OPTIONS') return r.fallback();
      if (p === '/api/auth/refresh') return json({ accessToken: 'test.' + user.nik, refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: false });
      if (p === '/api/directory/me') return json(me);
      if (p === '/api/me/ui-prefs/notif-card') return json('dismissed');
      if (p === '/api/me/permissions') return json(['chat.read', 'chat.write', 'chat.send', 'hub.use', 'directory.read']);
      if (p.startsWith('/hubs/')) return r.continue();
      if (p.startsWith('/api/chat') || p.startsWith('/api/presence/') || p.startsWith('/api/photos')) {
        if (s.hold && req.method() === 'GET' && p === s.hold.path) await s.hold.until;   // a slow history fetch
        if (req.method() === 'PUT' && /\/messages\/[0-9a-f-]+$/.test(p)) {
          s.puts.push(req.postData());
          if (s.failPut > 0) { s.failPut--; return json({ code: 'error' }, 500); }
        }
        return r.continue();
      }
      if (/^\/api\/(notifications|badges|calls|mail|calendar|directory|news|tickets|hub|search|projects|notes)/.test(p)) return json(p.includes('badge') || p.endsWith('/unread') ? { count: 0 } : []);
      return r.fulfill({ status: 404, contentType: 'application/json', headers: { 'access-control-allow-origin': '*' }, body: '{}' });
    });
    // s.holdRead: the hub's "MarkRead" waits, as on a slow network.
    await page.routeWebSocket(/\/hubs\/chat/, ws => {
      const server = ws.connectToServer();
      ws.onMessage(async m => { if (s.holdRead && String(m).includes('"target":"MarkRead"')) await s.holdRead; server.send(m); });
      server.onMessage(m => ws.send(m));
      ws.onClose((code, reason) => server.close({ code, reason }));
      server.onClose((code, reason) => ws.close({ code, reason }));
    });
    sessions.push(s);
    return s;
  };

  const shot = async (s, name) => { if (OUT) await s.page.screenshot({ path: `${OUT}/${name}.png` }); };
  const run = async (name, fn) => {
    if (process.env.ONLY && !name.includes(process.env.ONLY)) return;
    const before = sessions.length;
    try { await fn(); console.log('ok  ', name); }
    catch (e) { failed.push(name); for (const s of sessions.slice(before)) await shot(s, 'FAIL-' + failed.length).catch(() => {}); console.log('FAIL', name, '\n    ', e.message.split('\n').slice(0, 8).join('\n     ')); }
    for (const s of sessions.splice(before)) { await s.page.unrouteAll({ behavior: 'ignoreErrors' }).catch(() => {}); await s.ctx.close(); }
  };

  const dismissTour = s => s.page.click('.tut-x', { timeout: 3000 }).catch(() => {});
  const openChat = async (s, p = '/chat') => {
    await s.page.goto(BASE + p);
    await s.page.waitForSelector('.chat-area', { timeout: 90000 });
    await s.page.waitForSelector('.room-item', { state: 'attached', timeout: 60000 });
    await dismissTour(s);
  };
  const openRoom = async (s, id) => { await openChat(s, `/chat/${id}`); await s.page.waitForSelector('.messages > .msg', { timeout: 30000 }); await s.page.waitForSelector('.offline-banner', { state: 'detached', timeout: 30000 }); await opened(s, id); };
  const box = s => s.page.locator('.composer textarea.input-wrap').first();
  // The room's draft is in the composer. History can be on screen long before that (from the cache), and until then
  // typing is replaced by the draft and Edit is refused.
  const opened = (s, id) => s.page.locator(`.composer-wrap[data-draft-room="${id}"]`).waitFor({ state: 'attached', timeout: 30000 });
  const value = s => box(s).inputValue();
  const bar = s => s.page.locator('.edit-bar');
  const ask = s => s.page.locator('.ask-card');
  const row = (s, text) => s.page.locator('.messages > .msg', { has: s.page.locator(`.message-text:has-text("${text}")`) }).first();
  const type = async (s, text) => { await box(s).click(); await s.page.keyboard.type(text, { delay: 4 }); };
  const send = async (s, text) => { await type(s, text); await s.page.keyboard.press('Enter'); await row(s, text).locator('.bmeta:not(.ghost) .msg-status:not(.pending)').waitFor({ timeout: 30000 }); };
  const openMenu = async (s, loc) => { await loc.locator('.bubble').first().click({ button: 'right' }); await s.page.locator('.ctx-menu').waitFor(); };
  const menuItems = s => s.page.locator('.ctx-menu button, .ctx-menu a').allInnerTexts().then(a => a.map(t => t.trim()));
  const unique = () => Math.random().toString(36).slice(2, 7);
  const eventually = async (fn, what, ms = 5000) => { const end = Date.now() + ms; let last; for (;;) { try { if (await fn()) return; } catch (e) { last = e; } if (Date.now() > end) assert.fail(`${what}${last ? ': ' + last.message : ''}`); await new Promise(r => setTimeout(r, 100)); } };

  await run('ArrowUp edits my last message in the composer; the draft waits and comes back', async () => {
    const s = await open(ME); await openRoom(s, seed.dmRoomId);
    const tag = 'last-' + unique();
    await send(s, tag);
    await s.page.keyboard.press('ArrowUp');
    await bar(s).waitFor();
    assert.equal(await s.page.locator('.edit-bar .rq-name').innerText(), 'Editing message');
    assert.equal(await s.page.locator('.edit-bar .rq-text').innerText(), tag);
    assert.equal(await value(s), tag, 'the composer holds the message');
    assert.equal(await box(s).getAttribute('placeholder'), 'Edit your message');
    assert.equal(await s.page.locator('.composer .v6-plus, .composer .v6-send.mic').count(), 0, 'attach and voice are hidden');
    assert.ok(await s.page.locator('.composer .v6-smile').isVisible(), 'emoji stays');
    assert.ok(await s.page.locator('.composer .eb-save').isVisible(), 'Save is shown');
    await eventually(async () => (await row(s, tag).getAttribute('class')).includes('is-editing'), 'the edited row is highlighted');
    await s.page.keyboard.press('Escape');                       // nothing changed: closes at once
    await bar(s).waitFor({ state: 'detached' });
    assert.equal(await ask(s).count(), 0);

    await type(s, 'half a draft');
    await openMenu(s, row(s, tag));
    await s.page.locator('.ctx-menu button:has-text("Edit")').click();
    await bar(s).waitFor();
    await eventually(async () => (await value(s)) === tag, 'the message replaced the draft in the box');
    await s.page.keyboard.type(' fixed');
    await s.page.locator('.composer .v6-smile').click();
    await s.page.locator('.emoji-picker').waitFor();
    await s.page.waitForTimeout(400);                            // the picker takes the focus
    await s.page.keyboard.press('Escape');                       // closes the emoji picker only
    await s.page.locator('.emoji-picker').waitFor({ state: 'detached' });
    await s.page.waitForTimeout(400);
    assert.equal(await ask(s).count(), 0, 'one Escape, one layer');
    await eventually(() => s.page.evaluate(() => document.activeElement?.classList.contains('input-wrap')), 'the caret is back in the box');
    assert.equal(await bar(s).count(), 1, 'still editing');
    await s.page.keyboard.press('End');
    await s.page.keyboard.press('Shift+Enter');
    await s.page.keyboard.type('second line');
    assert.equal(await value(s), `${tag} fixed\nsecond line`, 'Shift+Enter adds a line');
    await shot(s, 'editing-1440');
    await s.page.keyboard.press('Enter');                        // Enter saves
    await bar(s).waitFor({ state: 'detached' });
    await eventually(async () => (await value(s)) === 'half a draft', 'the draft is back');
    await row(s, `${tag} fixed`).locator('.bmeta:not(.ghost) .edited').first().waitFor();
    assert.equal(s.puts.length, 1, 'one save');
    await box(s).fill('');
  });

  await run('Escape on changed text asks "Discard changes?"; Keep editing keeps, Discard restores the draft', async () => {
    const s = await open(ME); await openRoom(s, seed.dmRoomId);
    const tag = 'ask-' + unique();
    await send(s, tag);
    await type(s, 'my draft');
    await openMenu(s, row(s, tag)); await s.page.locator('.ctx-menu button:has-text("Edit")').click(); await bar(s).waitFor();
    await s.page.keyboard.type(' changed');
    await s.page.keyboard.press('Escape');
    await ask(s).waitFor();
    assert.equal(await s.page.locator('.ask-card .confirm-title').innerText(), 'Discard changes?');
    await eventually(() => s.page.evaluate(() => document.activeElement?.textContent.trim() === 'Keep editing'), 'Keep editing has the focus');
    await s.page.keyboard.press('Tab'); await s.page.keyboard.press('Tab');
    assert.ok(await s.page.evaluate(() => !!document.activeElement.closest('.ask-card')), 'Tab stays in the dialog');
    await shot(s, 'discard-1440');
    await s.page.waitForTimeout(300);                            // the page takes one Escape per 200 ms
    await s.page.keyboard.press('Escape');                       // Escape = keep editing
    await ask(s).waitFor({ state: 'detached' });
    assert.equal(await value(s), `${tag} changed`);
    await s.page.locator('.edit-bar .close-reply').click();
    await ask(s).waitFor();
    await s.page.locator('.ask-card button:has-text("Discard")').click();
    await bar(s).waitFor({ state: 'detached' });
    await eventually(async () => (await value(s)) === 'my draft', 'the draft is back');
    assert.equal(await row(s, `${tag} changed`).count(), 0, 'nothing was saved');
    assert.equal(s.puts.length, 0);
    await box(s).fill('');
  });

  await run('Switching conversation asks first when the text changed, and never carries edit mode over', async () => {
    const s = await open(ME); await openRoom(s, seed.dmRoomId);
    const tag = 'room-' + unique();
    await send(s, tag);
    await s.page.keyboard.press('ArrowUp'); await bar(s).waitFor();
    await s.page.keyboard.type(' x');
    await s.page.click('.room-item:has-text("Line 2 Daily")');
    await ask(s).waitFor();
    assert.ok(s.page.url().endsWith(`/chat/${seed.dmRoomId}`), 'still in the room');
    await s.page.locator('.ask-card button:has-text("Keep editing")').click();
    assert.equal(await value(s), `${tag} x`);
    await s.page.click('.room-item:has-text("Line 2 Daily")');
    await s.page.locator('.ask-card button:has-text("Discard")').click();
    await s.page.waitForSelector('.conv-header .header-name:has-text("Line 2 Daily")');
    assert.equal(await bar(s).count(), 0, 'the other room is not in edit mode');
    assert.equal(await value(s), '');
    // Unchanged text: switching just cancels.
    await s.page.click('.room-item:has-text("Ratna Wulandari")');
    await row(s, tag).waitFor();
    await opened(s, seed.dmRoomId);                              // the cached history shows before the room is open
    await box(s).click(); await s.page.keyboard.press('ArrowUp'); await bar(s).waitFor();
    await s.page.click('.room-item:has-text("Line 2 Daily")');
    await s.page.waitForSelector('.conv-header .header-name:has-text("Line 2 Daily")');
    assert.equal(await ask(s).count(), 0);
    assert.equal(await bar(s).count(), 0);
  });

  await run('A room still loading offers no Edit: the draft and the typed text survive', async () => {
    const s = await open(ME); await openRoom(s, seed.dmRoomId);
    const tag = 'slow-' + unique();
    await send(s, tag);
    await type(s, 'draft to keep');
    await s.page.click('.room-item:has-text("Line 2 Daily")');
    await s.page.waitForSelector('.conv-header .header-name:has-text("Line 2 Daily")');
    let release;
    s.hold = { path: `/api/chat/rooms/${seed.dmRoomId}/messages`, until: new Promise(r => release = r) };
    await s.page.click('.room-item:has-text("Ratna Wulandari")');
    await row(s, tag).waitFor();                                 // the cached history is on screen already
    await box(s).click(); await s.page.keyboard.press('ArrowUp');
    await s.page.waitForTimeout(600);
    assert.equal(await bar(s).count(), 0, 'ArrowUp does not start an edit yet');
    await openMenu(s, row(s, tag));
    assert.ok(!(await menuItems(s)).includes('Edit'), 'the menu offers no Edit yet');
    await s.page.keyboard.press('Escape');
    await s.page.locator('.ctx-menu').waitFor({ state: 'detached' });
    release(); s.hold = null;
    await eventually(async () => (await value(s)) === 'draft to keep', 'the draft is there after the load');
    await openMenu(s, row(s, tag));
    await s.page.locator('.ctx-menu button:has-text("Edit")').click();
    await bar(s).waitFor();
    await eventually(async () => (await value(s)) === tag, 'editing works once the room has loaded');
    await s.page.locator('.edit-bar .close-reply').click();
    await eventually(async () => (await value(s)) === 'draft to keep', 'and the draft is still there');
    await box(s).fill('');
  });

  await run('Edit is offered as soon as the draft is back, not only after the read was answered', async () => {
    const s = await open(ME); await openRoom(s, seed.dmRoomId);
    const tag = 'read-' + unique();
    await send(s, tag);
    await type(s, 'draft waiting');
    await s.page.click('.room-item:has-text("Line 2 Daily")');
    await s.page.waitForSelector('.conv-header .header-name:has-text("Line 2 Daily")');
    await post(RATNA, seed.dmRoomId, 'news-' + unique(), 'text');   // something to mark read on the way back
    await s.page.locator('.room-item:has-text("Ratna Wulandari") .room-unread-pill').waitFor();
    let release;
    s.holdRead = new Promise(r => release = r);
    await s.page.click('.room-item:has-text("Ratna Wulandari")');
    await eventually(async () => (await value(s)) === 'draft waiting', 'the draft is in the box');
    await openMenu(s, row(s, tag));
    assert.ok((await menuItems(s)).includes('Edit'), 'the menu offers Edit');
    await s.page.locator('.ctx-menu button:has-text("Edit")').click();
    await bar(s).waitFor();
    await eventually(async () => (await value(s)) === tag, 'the message is in the box');
    release(); s.holdRead = null;
    await s.page.waitForTimeout(500);
    assert.equal(await value(s), tag, 'the answer does not disturb the edit');
    await s.page.locator('.edit-bar .close-reply').click();
    await eventually(async () => (await value(s)) === 'draft waiting', 'and the draft comes back');
    await box(s).fill('');
  });

  await run('Dark mode: "Discard" is white on red, also under the pointer', async () => {
    const s = await open(ME, { theme: 'dark' }); await openRoom(s, seed.dmRoomId);
    const tag = 'dark-' + unique();
    await send(s, tag);
    await s.page.keyboard.press('ArrowUp'); await bar(s).waitFor();
    await s.page.keyboard.type(' x');
    await s.page.keyboard.press('Escape');
    const yes = s.page.locator('.ask-card button:has-text("Discard")');
    const look = () => yes.evaluate(e => [getComputedStyle(e).color, getComputedStyle(e).backgroundColor]);
    await yes.waitFor();
    assert.deepEqual(await look(), ['rgb(255, 255, 255)', 'rgb(196, 39, 28)']);
    await yes.hover(); await s.page.waitForTimeout(400);
    assert.deepEqual(await look(), ['rgb(255, 255, 255)', 'rgb(196, 39, 28)'], 'hover');
    await yes.click();
  });

  await run('A failed save keeps the text and offers Try again', async () => {
    const s = await open(ME); await openRoom(s, seed.dmRoomId);
    const tag = 'fail-' + unique();
    await send(s, tag);
    s.failPut = 1;
    await s.page.keyboard.press('ArrowUp'); await bar(s).waitFor();
    await s.page.keyboard.type(' v2');
    await s.page.keyboard.press('Enter');
    await s.page.locator('.edit-err').waitFor();
    assert.match(await s.page.locator('.edit-err').innerText(), /Couldn't save your edit\. Your text is still here\./);
    assert.equal(await value(s), `${tag} v2`, 'the text is still there');
    await shot(s, 'save-failed-1440');
    await s.page.locator('.edit-err button:has-text("Try again")').click();
    await bar(s).waitFor({ state: 'detached' });
    await row(s, `${tag} v2`).locator('.bmeta:not(.ghost) .edited').first().waitFor();
  });

  await run('@mention works while editing, and the other person sees the edit live', async () => {
    const s = await open(ME), other = await open(RATNA);
    await openRoom(s, seed.groupRoomId); await openRoom(other, seed.groupRoomId);
    const tag = 'men-' + unique();
    await send(s, tag);
    await row(other, tag).waitFor();
    await s.page.keyboard.press('ArrowUp'); await bar(s).waitFor();
    await s.page.keyboard.type(' @Rat');
    await s.page.locator('.mention-popup').waitFor();
    await shot(s, 'mention-1440');
    await s.page.keyboard.press('Enter');                        // picks, does not save
    assert.equal(s.puts.length, 0);
    await eventually(async () => (await value(s)).includes('@Ratna Wulandari'), 'the pick landed');
    await s.page.keyboard.press('Enter');
    await bar(s).waitFor({ state: 'detached' });
    await row(other, tag).locator('.mention').waitFor({ timeout: 15000 });
    await row(other, tag).locator('.bmeta:not(.ghost) .edited').first().waitFor();
  });

  await run('A caption can be edited, emptied and typed again; a photo sent bare has no Edit', async () => {
    const s = await open(ME); await openRoom(s, seed.groupRoomId);
    const tag = 'cap-' + unique();
    const attach = async (file, caption) => {
      const before = await s.page.locator('.messages > .msg.sent .msg-attachments').count();
      await s.page.locator('.composer input[type=file]').first().setInputFiles(IMG(file));
      const cap = s.page.locator('textarea[aria-label="Caption media"]');
      await cap.waitFor({ timeout: 30000 });
      if (caption) await cap.fill(caption);
      await cap.press('Enter');
      await eventually(async () => (await s.page.locator('.messages > .msg.sent .msg-attachments').count()) > before && (await s.page.locator('.msg.pending').count()) === 0, 'the photo was sent', 30000);
      return s.page.locator('.messages > .msg.sent', { has: s.page.locator('.msg-attachments') }).last();
    };
    const captioned = await attach('icon-512.png', tag);
    const id = await captioned.getAttribute('data-msg-id');
    const mine = () => s.page.locator(`.messages > .msg[data-msg-id="${id}"]`);
    await openMenu(s, mine()); await s.page.locator('.ctx-menu button:has-text("Edit")').click(); await bar(s).waitFor();
    assert.equal(await s.page.locator('.edit-bar .rq-name').innerText(), 'Editing caption');
    assert.equal(await box(s).getAttribute('placeholder'), 'Add a caption');
    await box(s).fill('');
    assert.ok(await s.page.locator('.eb-save').isEnabled(), 'an empty caption can be saved');
    await s.page.keyboard.press('Enter');
    await bar(s).waitFor({ state: 'detached' });
    await eventually(async () => (await mine().locator('.message-text').count()) === 0, 'the caption is gone');
    await mine().locator('.bmeta:not(.ghost) .edited').first().waitFor();
    await openMenu(s, mine());
    assert.ok((await menuItems(s)).includes('Edit'), 'an emptied caption can be typed again');
    await s.page.locator('.ctx-menu button:has-text("Edit")').click(); await bar(s).waitFor();
    await type(s, tag + ' again'); await s.page.keyboard.press('Enter');
    await eventually(async () => (await mine().locator('.message-text').innerText()).includes(tag + ' again'), 'the caption is back');

    const bare = await attach('icon-192.png', '');
    await openMenu(s, bare);
    assert.ok(!(await menuItems(s)).includes('Edit'), 'a photo sent without a caption has nothing to edit');
  });

  await run('Edit is offered for text only: not for a poll, a note or a sticker', async () => {
    await post(ME, seed.dmRoomId, '[poll]{"Question":"Now?","Options":["A","B"],"AllowMultiple":false,"Votes":{}}', 'poll');
    await post(ME, seed.dmRoomId, 'fluent:thumbs-up', 'sticker');
    const s = await open(ME); await openRoom(s, seed.dmRoomId);
    for (const sel of ['.poll-card', '.sticker-msg']) {
      const msg = s.page.locator('.messages > .msg.sent', { has: s.page.locator(sel) }).last();
      await msg.locator('.bubble').first().click({ button: 'right', position: { x: 4, y: 4 } });
      await s.page.locator('.ctx-menu').waitFor();
      assert.ok(!(await menuItems(s)).includes('Edit'), `no Edit on ${sel}`);
      await s.page.keyboard.press('Escape');
      await s.page.locator('.ctx-menu').waitFor({ state: 'detached' });
      await s.page.waitForTimeout(300);
    }
  });

  await run('A thread reply is edited in the main composer and marked "edited" in the thread', async () => {
    const s = await open(ME), other = await open(RATNA);
    await openRoom(s, seed.groupRoomId); await openRoom(other, seed.groupRoomId);
    const tag = 'thr-' + unique();
    const openThread = async x => { await x.page.locator(`.messages > .msg[data-msg-id="${seed.threadParentId}"] .thread-link`).click(); await x.page.locator('.thread-panel .thread-input').waitFor(); };
    await openThread(s); await openThread(other);
    await s.page.locator('.thread-input').fill(tag);
    await s.page.locator('.thread-input').press('Enter');
    const reply = x => x.page.locator('.thread-reply', { hasText: tag });
    await reply(s).waitFor(); await reply(other).waitFor();
    assert.equal(await reply(other).locator('.th-more').count(), 0, 'no menu on somebody else\'s reply');
    await reply(s).locator('.th-more').click();
    assert.deepEqual(await menuItems(s), ['Edit', 'Copy text']);
    await s.page.locator('.ctx-menu button:has-text("Edit")').click(); await bar(s).waitFor();
    assert.equal(await s.page.locator('.edit-bar .rq-name').innerText(), 'Editing reply in thread');
    await eventually(async () => (await value(s)) === tag, 'the reply is in the box');
    await s.page.keyboard.type(' v2');
    await shot(s, 'thread-edit-1440');
    await s.page.keyboard.press('Enter');
    await bar(s).waitFor({ state: 'detached' });
    for (const x of [s, other]) await eventually(async () => (await reply(x).locator('.time').innerText()).startsWith('edited') && (await reply(x).innerText()).includes(tag + ' v2'), 'the thread shows the edit', 15000);
    // ArrowUp in the empty thread box edits my last reply.
    await s.page.locator('.thread-input').click(); await s.page.keyboard.press('ArrowUp');
    await bar(s).waitFor();
    assert.equal(await s.page.locator('.edit-bar .rq-name').innerText(), 'Editing reply in thread');
  });

  await run('No conversation: unread count, Show unread, aligned icons; Ctrl+K opens one thing', async () => {
    await post(RATNA, seed.dmRoomId, 'unread-' + unique(), 'text');
    const s = await open(ME); await openChat(s);
    const sub = s.page.locator('.chat-empty .sub');
    await eventually(async () => /You have \d+ unread chats?(, \d+ mentions? you)?\./.test(await sub.innerText()), 'the unread sentence');
    const icons = await s.page.$$eval('.chat-empty .empty-acts button:not(.mobile-only)', bs => bs.map(b => {
      const i = b.querySelector('.lucide').getBoundingClientRect(), t = b.querySelector('span').getBoundingClientRect();
      return Math.abs((i.top + i.height / 2) - (t.top + t.height / 2));
    }));
    assert.equal(icons.length, 3);
    for (const off of icons) assert.ok(off <= 1.5, `icon is ${off}px off its text`);
    await shot(s, 'empty-1440');
    await s.page.click('.chat-empty button:has-text("Show unread")');
    await eventually(() => s.page.evaluate(() => document.activeElement?.classList.contains('room-item')), 'focus moved to the first unread chat');
    assert.equal(await s.page.locator('.room-chip.on:has-text("Unread")').count(), 1);
    await s.page.keyboard.press('Enter');
    await s.page.waitForSelector('.conv-header .header-name');

    await openChat(s);
    await s.page.locator('.chat-empty .title').click();          // focus outside any input: where both listeners used to fire
    await s.page.keyboard.press('Control+k');
    await s.page.waitForTimeout(800);
    await shot(s, 'ctrl-k');
    const layers = await s.page.evaluate(() => ({ switcher: document.querySelectorAll('.quick-switcher').length, palette: document.querySelectorAll('.cp-backdrop').length }));
    console.log('     ctrl+k layers:', JSON.stringify(layers));
    assert.ok((layers.switcher > 0) !== (layers.palette > 0), 'exactly one of the two opens');
  });

  await run('Phone 390: long-press → Edit, save with the check button', async () => {
    const s = await open(ME, { width: 390, height: 844, phone: true });
    await openChat(s);                                          // from the list, so Back has somewhere to go
    await s.page.locator('.room-item:has-text("Ratna Wulandari")').tap();
    await s.page.waitForSelector('.messages > .msg', { timeout: 30000 });
    await opened(s, seed.dmRoomId);
    // The tour card covers the composer.
    await s.page.locator('.tut-x').click({ timeout: 6000 }).catch(() => {});   // the tour card arrives a moment later
    const tag = 'ph-' + unique();
    await type(s, tag); await s.page.keyboard.press('Enter');
    await row(s, tag).locator('.bmeta:not(.ghost) .msg-status:not(.pending)').waitFor();
    const b = await row(s, tag).locator('.bubble').boundingBox();
    const cdp = await s.ctx.newCDPSession(s.page);
    await cdp.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: [{ x: b.x + b.width / 2, y: b.y + b.height / 2 }] });
    await s.page.waitForTimeout(700);
    await cdp.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] });
    await s.page.locator('.m-chat-acts').waitFor();
    await s.page.waitForTimeout(1000);                          // ph-kit swallows the click that follows a long press
    await s.page.locator('.m-chat-amenu [role=menuitem]:has-text("Edit")').click();
    await bar(s).waitFor();
    await eventually(async () => (await value(s)) === tag, 'the message is in the box');
    await s.page.keyboard.type(' phone');
    await shot(s, 'editing-390');
    await s.page.locator('.eb-save').tap();
    await bar(s).waitFor({ state: 'detached' });
    await row(s, `${tag} phone`).locator('.bmeta:not(.ghost) .edited').first().waitFor();
    // Back with changed text asks.
    await type(s, ''); await s.page.keyboard.press('ArrowUp'); await bar(s).waitFor();
    await s.page.keyboard.type(' z');
    await s.page.locator('.conv-header .m-back').tap();
    await ask(s).waitFor();
    await shot(s, 'discard-390');
    await s.page.locator('.ask-card button:has-text("Keep editing")').tap();
    assert.equal(await value(s), `${tag} phone z`);
    await s.page.goBack();                                      // the system Back button
    await ask(s).waitFor();
    assert.ok(s.page.url().endsWith(`/chat/${seed.dmRoomId}`), 'still in the room');
    await s.page.locator('.ask-card button:has-text("Discard")').tap();
    await eventually(() => s.page.url().endsWith('/chat'), 'left for the list');
    await s.page.locator('.room-item').first().waitFor();
    assert.equal(await s.page.locator('.edit-bar').count(), 0);
  });

  await run('Phone 390: Back asks about a changed edit even while the read is not answered yet', async () => {
    const s = await open(ME, { width: 390, height: 844, phone: true });
    await openChat(s);                                          // from the list, so Back has somewhere to go
    const openDm = async () => { await s.page.locator('.room-item:has-text("Ratna Wulandari")').tap(); await opened(s, seed.dmRoomId); };
    await openDm();
    await s.page.locator('.tut-x').click({ timeout: 6000 }).catch(() => {});
    const tag = 'phread-' + unique();
    await type(s, tag); await s.page.keyboard.press('Enter');
    await row(s, tag).locator('.bmeta:not(.ghost) .msg-status:not(.pending)').waitFor();
    await s.page.locator('.conv-header .m-back').tap();
    await post(RATNA, seed.dmRoomId, 'news-' + unique(), 'text');
    await s.page.locator('.room-item:has-text("Ratna Wulandari") .room-unread-pill').waitFor();
    let release;
    s.holdRead = new Promise(r => release = r);
    await openDm();
    await box(s).click(); await s.page.keyboard.press('ArrowUp'); await bar(s).waitFor();
    await s.page.keyboard.type(' changed');
    await s.page.goBack();
    await ask(s).waitFor();
    assert.ok(s.page.url().endsWith(`/chat/${seed.dmRoomId}`), 'still in the room');
    release(); s.holdRead = null;
    await s.page.locator('.ask-card button:has-text("Keep editing")').tap();
    assert.equal(await value(s), `${tag} changed`);
  });

  await browser.close();
  if (errors.length) console.log('page errors:\n  ' + errors.join('\n  '));
  console.log(failed.length ? `${failed.length} failed` : 'all passed');
  process.exit(failed.length || errors.length ? 1 : 0);
})();
