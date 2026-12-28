// Coming back to the list and opening the SAME chat again, and leaving a chat while it is still loading, in real Chromium with
// real taps, clicks and the browser's Back. A slow load is a GET the test holds until it releases it. Also choosing another chat
// (click, tap, notification or link) before the first has loaded: the newest one wins, and nothing of the old one lands on it.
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
  const ME = users.find(u => u.nik === 'ME-1'), RATNA = users.find(u => u.nik === '19-0100'), BUDI = users.find(u => u.nik === '19-0500');
  const api = async (method, url, body) => {
    const r = await fetch(API + url, { method, headers: { authorization: 'Bearer test.' + ME.nik, 'content-type': 'application/json' }, body: body && JSON.stringify(body) });
    assert.ok(r.ok, `${method} ${url}: ${r.status}`);
    return r.json().catch(() => null);
  };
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
    const s = { page, ctx, holds: [], roomGets: [], bellReads: [], bellUnread: 0 };
    await page.route(API + '/**', async r => {
      const req = r.request(), p = new URL(req.url()).pathname;
      const json = body => r.fulfill({ status: 200, contentType: 'application/json', headers: { 'access-control-allow-origin': '*' }, body: JSON.stringify(body) });
      if (req.method() === 'OPTIONS') return r.fallback();
      if (p === '/api/auth/refresh') return json({ accessToken: 'test.' + ME.nik, refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: false });
      if (p === '/api/directory/me') return json(me);
      if (p === '/api/me/ui-prefs/notif-card') return json('dismissed');
      if (p === '/api/me/permissions') return json(['chat.read', 'chat.write', 'chat.send', 'hub.use', 'directory.read']);
      if (req.method() === 'GET' && /^\/api\/chat\/rooms\/[0-9a-f-]+$/.test(p)) s.roomGets.push(p);
      if (s.bellUnread && p === '/api/notifications/v1/inbox') return json({ items: [], unreadCount: s.bellUnread, total: 0, page: 1, pageSize: 6 });
      if (p === '/api/notifications/v1/read-by-target') { s.bellReads.push(JSON.parse(req.postData()).id); return json({ updated: 0 }); }
      const held = req.method() === 'GET' && s.holds.find(h => !(h.once && h.hits) && h.paths.includes(p));
      if (held) { held.hits++; await held.until; if (held.reply !== undefined) return json(held.reply); }
      if (p.startsWith('/hubs/') || p.startsWith('/api/chat') || p.startsWith('/api/presence/') || p.startsWith('/api/photos')) return r.continue();
      if (/^\/api\/(notifications|badges|calls|mail|calendar|directory|news|tickets|hub|search|projects|notes)/.test(p)) return json(p.includes('badge') || p.endsWith('/unread') ? { count: 0 } : []);
      return r.fulfill({ status: 404, contentType: 'application/json', headers: { 'access-control-allow-origin': '*' }, body: '{}' });
    });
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

  // ── Leaving a chat that is still loading ──

  const GROUP = 'Line 2 Daily';
  const room = id => [`/api/chat/rooms/${id}`, `/api/chat/rooms/${id}/messages`];   // details + history: what "loading" waits for
  /// Holds the GETs of `paths` until release(); `reply` answers them with that body instead of the server's.
  const hold = (s, paths, { reply, once = false } = {}) => {
    let done; const h = { paths, reply, once, hits: 0, until: new Promise(r => done = r) };
    s.holds.push(h);
    h.asked = () => eventually(() => h.hits > 0, `never asked for ${paths[0]}`);
    h.release = async () => { s.holds.splice(s.holds.indexOf(h), 1); done(); await s.page.waitForTimeout(1500); };   // time to land
    return h;
  };
  const box = s => s.page.locator('.composer textarea.input-wrap').first();
  const tap = (s, name) => s.page.locator(`.room-item:has(.room-name:text-is("${name}"))`).tap();
  const header = (s, name) => s.page.locator(`.conv-header .header-name:has-text("${name}")`);
  const roomShown = async (s, id, name, what) => {
    await eventually(async () => path(s) === `/chat/${id}` && await header(s, name).isVisible() && await box(s).isVisible()
      && await s.page.locator('.messages > .msg').count() > 0, `${what}: ${name} did not open (at ${path(s)})`)
      .catch(async e => { e.message += `; on screen: ${await s.page.locator('.conv-header .header-name').allInnerTexts()}`; throw e; });
    await look(s);
  };
  const stillList = async (s, what) => { await isList(s, what); await s.page.waitForTimeout(500); await isList(s, `${what}, a moment later`); };
  const openAndType = async (s, name, id, text) => {
    await tap(s, name); await roomShown(s, id, name, 'draft'); await dismissTour(s, 300);
    await box(s).click(); await s.page.keyboard.type(text);
    await chevron(s); await isList(s, 'draft saved');
  };
  const budiDm = async () => {
    const dm = await api('POST', '/api/chat/rooms/dm', { recipientId: BUDI.id });
    await api('POST', `/api/chat/rooms/${dm.id}/messages`, { content: 'budi-only', type: 'text', idempotencyKey: crypto.randomUUID() });
    return dm.id;
  };

  await run("Phone: Back before a chat has loaded lands on the list and stays there (the browser's Back)", async () => {
    const s = await open(); await openChat(s);
    const slow = hold(s, room(seed.dmRoomId));
    await tapChat(s); await slow.asked();
    await s.page.goBack(); await stillList(s, 'back while loading');
    await slow.release(); await stillList(s, 'after the load landed');
    await tapChat(s); await isOpen(s, 'tap again');
  });

  await run('Phone: the on-screen back while a cached chat refreshes lands on the list and stays there', async () => {
    const s = await open(); await openChat(s);
    await tapChat(s); await isOpen(s, 'first open'); await dismissTour(s, 300);
    await chevron(s); await isList(s, 'back');
    const slow = hold(s, room(seed.dmRoomId));
    await tapChat(s); await slow.asked(); await header(s, NAME).waitFor();
    await chevron(s); await stillList(s, 'back while loading');
    await slow.release(); await stillList(s, 'after the load landed');
    await tapChat(s); await isOpen(s, 'tap again');
  });

  await run('Phone: Back, then another chat before the first has loaded: the slow one never takes over, both drafts stay', async () => {
    const s = await open(); await openChat(s);
    await openAndType(s, NAME, seed.dmRoomId, 'draft for Ratna');
    await openAndType(s, GROUP, seed.groupRoomId, 'draft for Line 2');
    const slow = hold(s, room(seed.dmRoomId));
    await tapChat(s); await slow.asked();
    await s.page.goBack(); await isList(s, 'back while loading');
    await tap(s, GROUP); await roomShown(s, seed.groupRoomId, GROUP, 'the other chat');
    assert.equal(await box(s).inputValue(), 'draft for Line 2');
    await slow.release();
    await roomShown(s, seed.groupRoomId, GROUP, 'after the slow one landed');
    assert.equal(await box(s).inputValue(), 'draft for Line 2', 'the composer is untouched');
    assert.equal(await s.page.locator('.messages > .msg', { hasText: 'line 2 report go out' }).count(), 0, "no message of the abandoned chat");
    await chevron(s); await isList(s, 'back from the group');
    await tapChat(s); await isOpen(s, 'the abandoned chat');
    assert.equal(await box(s).inputValue(), 'draft for Ratna', 'its draft survived being left while loading');
    await box(s).fill(''); await chevron(s); await isList(s, 'tidy');
    await tap(s, GROUP); await roomShown(s, seed.groupRoomId, GROUP, 'tidy'); await box(s).fill('');
  });

  await run('Phone: Back, then the same chat again before it has loaded: it opens once, the draft stays', async () => {
    const s = await open(); await openChat(s);
    await openAndType(s, NAME, seed.dmRoomId, 'still here');
    const slow = hold(s, room(seed.dmRoomId));
    for (let i = 1; i <= 3; i++) {
      await tapChat(s); await eventually(() => slow.hits >= i, `load ${i} never asked`);
      await s.page.goBack(); await isList(s, `back ${i} while loading`);
    }
    await tapChat(s); await eventually(() => path(s) === `/chat/${seed.dmRoomId}`, 'tapped again');
    await slow.release();
    await isOpen(s, 'after the load landed');
    assert.equal(await box(s).inputValue(), 'still here');
    await box(s).fill('');
  });

  await run('Phone: Back that leaves Chat altogether while a chat loads keeps its draft', async () => {
    const s = await open(); await openChat(s);
    await openAndType(s, NAME, seed.dmRoomId, 'kept across pages');
    await s.page.evaluate(() => Blazor.navigateTo('/notifications')); await eventually(() => path(s) === '/notifications', 'left Chat');
    const slow = hold(s, room(seed.dmRoomId));
    await followLink(s); await slow.asked();
    await s.page.goBack(); await eventually(() => path(s) === '/notifications', 'back to the page before');
    await slow.release();
    await followLink(s); await isOpen(s, 'opened again');
    assert.equal(await box(s).inputValue(), 'kept across pages');
    await box(s).fill('');
  });

  await run("Phone: the abandoned chat's late pins never show in the chat opened next", async () => {
    const budi = await budiDm();
    const message = (await api('GET', `/api/chat/rooms/${seed.dmRoomId}/messages?pageSize=50`)).items.find(m => m.type === 'text');
    await api('POST', `/api/chat/rooms/${seed.dmRoomId}/pins/${message.id}`);
    try {
      const s = await open(); await openChat(s);
      const pins = hold(s, [`/api/chat/rooms/${seed.dmRoomId}/pins`]);
      await tapChat(s); await pins.asked(); await isOpen(s, 'first chat');
      await chevron(s); await isList(s, 'back');
      await tap(s, BUDI.name); await roomShown(s, budi, BUDI.name, 'the next chat');
      await pins.release();
      assert.equal(await s.page.locator('.sticky-pinned-bar').count(), 0, "the other chat's pinned bar");
    } finally { await api('DELETE', `/api/chat/rooms/${seed.dmRoomId}/pins/${message.id}`); }
  });

  await run('Desktop: Escape while a chat loads, then another: it opens, keeps the draft, ignores the late block answer', async () => {
    const budi = await budiDm();
    const s = await open({ phone: false }); await openChat(s);
    const row = name => s.page.locator(`.room-item:has(.room-name:text-is("${name}"))`);
    await row(NAME).click(); await isOpen(s, 'first open'); await dismissTour(s, 300);
    await box(s).click(); await s.page.keyboard.type('desktop draft');
    await row(BUDI.name).click(); await roomShown(s, budi, BUDI.name, 'away');
    const slow = hold(s, [...room(seed.dmRoomId)]);
    await row(NAME).click(); await slow.asked(); await header(s, NAME).waitFor();
    await s.page.locator('.messages').click({ position: { x: 5, y: 5 } });
    for (let n = 0; n < 3 && !await s.page.locator('.chat-empty').isVisible(); n++) { await s.page.waitForTimeout(300); await s.page.keyboard.press('Escape'); }
    await s.page.locator('.chat-empty').waitFor();
    await row(BUDI.name).click(); await roomShown(s, budi, BUDI.name, 'the next chat');
    await slow.release(); await roomShown(s, budi, BUDI.name, 'after the slow one landed');
    const blocked = hold(s, ['/api/chat/blocked-users'], { reply: [RATNA.id], once: true });
    await row(NAME).click(); await blocked.asked();
    assert.equal(await box(s).inputValue(), 'desktop draft', 'the draft survived Escape while loading');
    await s.page.waitForTimeout(300); await s.page.keyboard.press('Escape'); await s.page.locator('.chat-empty').waitFor();
    await row(BUDI.name).click(); await roomShown(s, budi, BUDI.name, 'the next chat again');
    await blocked.release();
    await header(s, BUDI.name).click();
    await s.page.locator('.inset-action-row', { hasText: 'Block contact' }).or(s.page.locator('.inset-action-row', { hasText: 'Unblock contact' })).first().waitFor();
    assert.equal(await s.page.locator('.inset-action-row', { hasText: 'Unblock contact' }).count(), 0, "Ratna's block answer landed on Budi");
    await s.page.waitForTimeout(300); await s.page.keyboard.press('Escape');          // closes the info panel
    await row(NAME).click(); await isOpen(s, 'tidy'); await box(s).fill('');
  });

  // ── Choosing another chat before the first has loaded ──

  const row = (s, name) => s.page.locator(`.room-item:has(.room-name:text-is("${name}"))`);
  const click = (s, name) => row(s, name).click();
  const link = (s, id) => s.page.evaluate(url => Blazor.navigateTo(url), `/chat/${id}`);
  const post = text => ({ content: text, type: 'text', idempotencyKey: crypto.randomUUID() });
  const history = async id => (await api('GET', `/api/chat/rooms/${id}/messages?pageSize=50`)).items.map(m => m.content);
  /// Drafts for both chats, each typed in its own composer; leaves the desktop on a third chat.
  const twoDrafts = async (s, third) => {
    for (const [name, id, text] of [[NAME, seed.dmRoomId, 'draft for Ratna'], [GROUP, seed.groupRoomId, 'draft for Line 2']]) {
      await click(s, name); await roomShown(s, id, name, 'draft'); await dismissTour(s, 300);
      await box(s).click(); await s.page.keyboard.type(text);
    }
    await click(s, BUDI.name); await roomShown(s, third, BUDI.name, 'away from both');
  };
  /// The newest choice is on screen and stays there; the page is not opening rooms back and forth.
  const settled = async (s, id, name, draft, what) => {
    await roomShown(s, id, name, what);
    await eventually(async () => (await box(s).inputValue()) === draft, `${what}: the composer should hold "${draft}"`);
    const gets = s.roomGets.length;
    await s.page.waitForTimeout(2000);
    assert.ok(s.roomGets.length - gets <= 0, `${what}: the page keeps re-opening rooms (${s.roomGets.length - gets} more requests)`);
    assert.equal(path(s), `/chat/${id}`);
    assert.ok(await header(s, name).isVisible(), `${what}: the header changed`);
  };

  await run('Desktop: a second chat picked while the first loads opens, and a message goes there', async () => {
    const budi = await budiDm();
    const s = await open({ phone: false }); await openChat(s); await twoDrafts(s, budi);
    const slow = hold(s, room(seed.dmRoomId));
    await click(s, NAME); await slow.asked();
    await click(s, GROUP); await roomShown(s, seed.groupRoomId, GROUP, 'the second chat, the first still loading');
    await slow.release(); await settled(s, seed.groupRoomId, GROUP, 'draft for Line 2', 'after the first landed');
    const tag = 'to-group-' + Math.random().toString(36).slice(2, 7);
    await box(s).fill(tag); await box(s).press('Enter');
    await eventually(async () => (await history(seed.groupRoomId)).includes(tag), 'the message is in the chat on screen');
    assert.ok(!(await history(seed.dmRoomId)).includes(tag), 'and not in the one picked first');
    // The sidebar moves this chat up when the message arrives over the hub, which can be after the server has it: a click
    // aimed while the rows are about to move lands on a neighbour.
    await eventually(async () => (await row(s, GROUP).innerText()).includes(tag), 'the list shows the message');
    await click(s, NAME); await settled(s, seed.dmRoomId, NAME, 'draft for Ratna', 'the first chat');
  });

  await run('Desktop: A, B, A before anything loads ends on A, with both drafts and no re-open loop', async () => {
    const budi = await budiDm();
    const s = await open({ phone: false }); await openChat(s); await twoDrafts(s, budi);
    const a = hold(s, room(seed.dmRoomId)), b = hold(s, room(seed.groupRoomId));
    await click(s, NAME); await a.asked();
    await click(s, GROUP); await b.asked();
    await click(s, NAME); await eventually(() => path(s) === `/chat/${seed.dmRoomId}`, 'back on A');
    await b.release(); await a.release();
    await settled(s, seed.dmRoomId, NAME, 'draft for Ratna', 'A again');
    await click(s, GROUP); await settled(s, seed.groupRoomId, GROUP, 'draft for Line 2', 'B');
  });

  await run('Desktop: hammering between two chats ends on the last one, with both drafts and no re-open loop', async () => {
    const budi = await budiDm();
    const s = await open({ phone: false }); await openChat(s); await twoDrafts(s, budi);
    for (let i = 0; i < 6; i++) { await click(s, NAME); await click(s, GROUP); }
    await settled(s, seed.groupRoomId, GROUP, 'draft for Line 2', 'last click');
    await click(s, NAME); await settled(s, seed.dmRoomId, NAME, 'draft for Ratna', 'the other one');
  });

  await run('Phone: a notification or link to another chat while the first loads opens it; A, B, A too', async () => {
    const s = await open(); await openChat(s);
    await openAndType(s, NAME, seed.dmRoomId, 'draft for Ratna');
    await openAndType(s, GROUP, seed.groupRoomId, 'draft for Line 2');
    const slow = hold(s, room(seed.dmRoomId));
    await tapChat(s); await slow.asked();
    await link(s, seed.groupRoomId); await roomShown(s, seed.groupRoomId, GROUP, 'the linked chat, the first still loading');
    await slow.release(); await settled(s, seed.groupRoomId, GROUP, 'draft for Line 2', 'after the first landed');
    const a = hold(s, room(seed.dmRoomId));
    await link(s, seed.dmRoomId); await a.asked();
    await link(s, seed.groupRoomId); await roomShown(s, seed.groupRoomId, GROUP, 'B again');
    await link(s, seed.dmRoomId); await eventually(() => path(s) === `/chat/${seed.dmRoomId}`, 'A again');
    await a.release(); await settled(s, seed.dmRoomId, NAME, 'draft for Ratna', 'A, B, A');
  });

  await run('Desktop: a saved-message jump still lands; picking another chat first drops it', async () => {
    const budi = await budiDm();
    const message = (await api('GET', `/api/chat/rooms/${seed.groupRoomId}/messages?pageSize=50`)).items.find(m => m.type === 'text');
    await api('POST', `/api/chat/saved/${message.id}`);
    try {
      const s = await open({ phone: false }); await openChat(s);
      await click(s, BUDI.name); await roomShown(s, budi, BUDI.name, 'start'); await dismissTour(s, 300);
      const savedCard = async () => {
        if (!await s.page.locator('.cgd-card').count()) {
          await s.page.locator('.room-more-menu-btn').click();
          await s.page.locator('.room-more-pop button', { hasText: 'Saved messages' }).click();
        }
        await s.page.locator('.cgd-card').first().click();
      };
      // Ratna's chat claims older pages, so a jump that wrongly landed there would go and fetch them.
      const claimsOlder = await api('GET', `/api/chat/rooms/${seed.dmRoomId}/messages?pageSize=50`);
      claimsOlder.totalCount = 999;
      const older = [];
      s.page.on('request', r => { if (r.url().includes(`/api/chat/rooms/${seed.dmRoomId}/messages?before=`)) older.push(r.url()); });
      const group = hold(s, room(seed.groupRoomId)), dm = hold(s, [`/api/chat/rooms/${seed.dmRoomId}/messages`], { reply: claimsOlder });
      await savedCard(); await group.asked();
      await click(s, NAME); await dm.asked(); await dm.release(); await group.release();
      await roomShown(s, seed.dmRoomId, NAME, 'the chat picked instead');
      assert.equal(older.length, 0, 'the dropped jump searched the other chat');
      await savedCard(); await roomShown(s, seed.groupRoomId, GROUP, 'the card');
      await s.page.locator(`.messages > .msg[data-msg-id="${message.id}"].highlighted`).waitFor({ timeout: 10000 });
    } finally { await api('DELETE', `/api/chat/saved/${message.id}`); }
  });

  // ── The old chat's late profile ──

  const oldProfile = () => ({ nik: '', name: NAME, department: 'Old Room Dept', email: RATNA.email, status: 'online', userId: RATNA.id });

  await run("Phone: the previous person's late profile does not land in the open contact info", async () => {
    const budi = await budiDm();
    const s = await open(); await openChat(s);
    const profile = hold(s, [`/api/chat/users/${RATNA.id}`], { reply: oldProfile() });
    await tapChat(s); await profile.asked(); await isOpen(s, 'first chat');
    await chevron(s); await isList(s, 'back');
    await tap(s, BUDI.name); await roomShown(s, budi, BUDI.name, 'the next chat');
    await header(s, BUDI.name).tap();
    const info = s.page.locator('.m-chat-info small').first();
    await eventually(async () => /ICT/.test(await info.innerText()), "Budi's department shows");
    await profile.release();
    assert.doesNotMatch(await info.innerText(), /Old Room Dept/, "the other person's department");
  });

  await run("Desktop: the previous person's late profile does not land in the open info panel", async () => {
    const budi = await budiDm();
    const s = await open({ phone: false }); await openChat(s);
    const profile = hold(s, [`/api/chat/users/${RATNA.id}`], { reply: oldProfile() });
    await click(s, NAME); await profile.asked(); await isOpen(s, 'first chat'); await dismissTour(s, 300);
    await click(s, BUDI.name); await roomShown(s, budi, BUDI.name, 'the next chat');
    await header(s, BUDI.name).click();
    const card = s.page.locator('.panel-main-col').first();   // the contact card: a wrong profile would empty it
    await eventually(async () => /ICT/.test(await card.innerText()), "Budi's department shows");
    await profile.release();
    assert.match(await card.innerText(), /ICT/, "Budi's own department is still there");
    assert.doesNotMatch(await card.innerText(), /Old Room Dept/, "the other person's department");
  });

  // ── The bell ──

  await run('A chat left before it loaded keeps its bell notification; the chat that opens marks its own', async () => {
    const budi = await budiDm();
    for (const phone of [true, false]) {
      const s = await open({ phone }); s.bellUnread = 2;
      const bell = s.page.waitForResponse(r => r.url().includes('/api/notifications/v1/inbox'), { timeout: 90000 });
      await openChat(s); await bell; await s.page.waitForTimeout(500);
      const slow = hold(s, room(seed.dmRoomId));
      if (phone) { await tapChat(s); await slow.asked(); await s.page.goBack(); await isList(s, 'back'); await tap(s, BUDI.name); }
      else { await click(s, NAME); await slow.asked(); await click(s, BUDI.name); }
      await roomShown(s, budi, BUDI.name, 'the chat that does open');
      await slow.release();
      const size = phone ? 'phone' : 'desktop';
      assert.ok(!s.bellReads.includes(seed.dmRoomId), `${size}: the chat left while loading was marked read`);
      await eventually(() => s.bellReads.includes(budi), `${size}: the open chat was not marked read`);
    }
  });

  await browser.close();
  if (errors.length) console.log('page errors:\n  ' + errors.join('\n  '));
  console.log(failed.length ? `${failed.length} failed` : 'all passed');
  process.exit(failed.length || errors.length ? 1 : 0);
})();
