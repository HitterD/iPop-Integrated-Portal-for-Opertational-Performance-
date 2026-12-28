// The microphone stops the moment the recording's chat or page is left by any road (module, Back, reload, sign-out, a call,
// another tab), a dropped recording says so, a voice message the server refuses is kept with "Try again", and a dialog raised
// from the info panel works on the first click. Real Chromium with its fake microphone, real clicks and taps, over the
// real Chat API (tests/IPop.ChatApiHost). Sign-in and the shell's other modules are stubbed; nothing leaves the loopback.
// Run: BASE=http://127.0.0.1:5173 CHAT_API=http://127.0.0.1:5295 node tests/chat-recording-dialogs.browser.cjs   (CHROME=<path>, ONLY=<text> optional)
const { chromium } = require('playwright');
const assert = require('node:assert/strict');

const BASE = process.env.BASE || 'http://127.0.0.1:5173';
const API = process.env.CHAT_API;
if (!API) { console.error('CHAT_API is not set (start tests/IPop.ChatApiHost and pass its URL)'); process.exit(2); }
const RUN = Math.random().toString(36).slice(2, 6);
const RATNA_NAME = 'Ratna Wulandari', GROUP = 'Line 2 Daily', CREW = 'Voice ' + RUN;

(async () => {
  const users = await (await fetch(API + '/__test/users')).json();
  const seed = await (await fetch(API + '/__test/seed')).json();
  const U = nik => users.find(u => u.nik === nik);
  const ME = U('ME-1'), RATNA = U('19-0100'), BUDI = U('19-0500');
  const api = async (method, url, body) => {
    const r = await fetch(API + url, { method, headers: { authorization: 'Bearer test.' + ME.nik, 'content-type': 'application/json' }, body: body && JSON.stringify(body) });
    assert.ok(r.ok, `${method} ${url}: ${r.status}`);
    return r.json().catch(() => null);
  };
  const DM = seed.dmRoomId, GRP = seed.groupRoomId;
  const crew = (await api('POST', '/api/chat/rooms/group', { name: CREW, memberIds: [RATNA.id, BUDI.id] })).id;
  await api('POST', `/api/chat/rooms/${crew}/messages`, { content: 'crew hello', type: 'text', idempotencyKey: crypto.randomUUID() });
  const voices = async id => (await api('GET', `/api/chat/rooms/${id}/messages?pageSize=50`)).items.filter(m => m.content === '(voice)').length;

  const browser = await chromium.launch({ args: ['--use-fake-ui-for-media-stream', '--use-fake-device-for-media-stream'], ...(process.env.CHROME ? { executablePath: process.env.CHROME } : {}) });
  const errors = [], sessions = [], failed = [];
  const sleep = ms => new Promise(r => setTimeout(r, ms));

  const open = async ({ phone = false, theme = 'light', calls = false } = {}) => {
    const ctx = await browser.newContext({ viewport: phone ? { width: 390, height: 844 } : { width: 1440, height: 900 }, serviceWorkers: 'block', hasTouch: phone, isMobile: phone, permissions: ['microphone'] });
    await ctx.addInitScript(([nik, theme]) => {
      try { localStorage.setItem('ipop.refresh', 'r'); localStorage.setItem('onboarded@' + nik, '1'); localStorage.setItem('ipop-theme', theme); } catch {}
      // Every microphone the page is given is remembered; window.__gate, when set, is the permission prompt still open.
      window.__mics = [];
      const real = navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);
      navigator.mediaDevices.getUserMedia = async c => { if (window.__gate) await window.__gate; const s = await real(c); window.__mics.push(s); return s; };
    }, [ME.nik, theme]);
    const page = await ctx.newPage();
    page.on('pageerror', e => errors.push(e.message));
    page.on('console', m => { if (m.type() === 'error' && /Unhandled exception/i.test(m.text())) errors.push(m.text().slice(0, 400)); });
    const me = { nik: ME.nik, name: ME.name, position: null, department: 'ICT', departmentCode: 'ICT', site: 'HQ', siteCode: 'HQ', manager: null, email: ME.email,
      extension: null, location: null, status: 'online', roles: ['Employee'], userId: ME.id };
    // stubs: "METHOD /path" answered here (and never reaching the server); holds: kept waiting until released; asked: what was requested.
    const s = { page, ctx, stubs: {}, holds: [], asked: [], calls, callHub: null };
    s.wire = async page => {
    if (calls) await page.routeWebSocket(/\/hubs\/calls/, ws => { s.callHub = ws; ws.onMessage(m => { if (String(m).includes('"protocol"')) ws.send('{}\x1e'); }); });
    await page.route(/\/appsettings[^/]*\.json/, r => r.fulfill({ contentType: 'application/json', body: JSON.stringify({ ApiBase: API }) }));
    await page.route(API + '/**', async r => {
      const req = r.request(), p = new URL(req.url()).pathname, key = `${req.method()} ${p}`;
      const json = (body, status = 200) => r.fulfill({ status, contentType: 'application/json', headers: { 'access-control-allow-origin': '*' }, body: JSON.stringify(body) });
      if (req.method() === 'OPTIONS') return r.fallback();
      s.asked.push(key);
      const held = s.holds.find(h => h.key === key); if (held) { held.count++; await held.until; }
      if (s.stubs[key]) return json(s.stubs[key].body, s.stubs[key].status);
      if (p === '/api/auth/refresh') return json({ accessToken: 'test.' + ME.nik, refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: false });
      if (p === '/api/directory/me') return json(me);
      if (p === '/api/me/ui-prefs/notif-card') return json('dismissed');
      if (p === '/api/me/permissions') return json(['chat.read', 'chat.write', 'chat.send', 'hub.use', 'directory.read']);
      if (calls && p === '/hubs/calls/negotiate') return json({ negotiateVersion: 1, connectionId: 'c', connectionToken: 't', availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }] });
      if (p.startsWith('/hubs/') || p.startsWith('/api/chat') || p.startsWith('/api/presence/') || p.startsWith('/api/photos')) return r.continue();
      if (/^\/api\/(notifications|badges|calls|mail|calendar|directory|news|tickets|hub|search|projects|notes|meetings)/.test(p)) return json(p.includes('badge') || p.endsWith('/unread') ? { count: 0 } : []);
      return json({}, 404);
    });
    };
    await s.wire(page);
    sessions.push(s);
    return s;
  };

  const run = async (name, fn) => {
    if (process.env.ONLY && !name.includes(process.env.ONLY)) return;
    const before = sessions.length;
    let timer; const stall = new Promise((_, no) => { timer = setTimeout(() => no(new Error('stalled: no result after 120 s')), 120000); });   // a stuck call fails by name
    try { await Promise.race([fn(), stall]); console.log('ok  ', name); }
    catch (e) { failed.push(name); console.log('FAIL', name, '\n    ', e.message.split('\n').slice(0, +process.env.LINES || 6).join('\n     ')); }
    for (const s of sessions.splice(before)) { for (const h of s.holds) h.done(); await s.page.unrouteAll({ behavior: 'ignoreErrors' }).catch(() => {}); await s.ctx.close(); }
    clearTimeout(timer);
  };

  const eventually = async (fn, what, ms = 8000) => { const end = Date.now() + ms; let last; for (;;) { try { if (await fn()) return; } catch (e) { last = e; } if (Date.now() > end) assert.fail(`${what}${last ? ': ' + last.message : ''}`); await sleep(100); } };
  const hold = (s, key) => { let done; const h = { key, count: 0, until: new Promise(r => done = r) }; h.done = done; s.holds.push(h);
    h.wanted = () => eventually(() => h.count > 0, `never asked for ${key}`);
    h.release = async () => { s.holds.splice(s.holds.indexOf(h), 1); done(); await s.page.waitForTimeout(1500); }; return h; };

  const path = s => new URL(s.page.url()).pathname;
  const row = (s, name) => s.page.locator(`.room-item:has(.room-name:text-is("${name}"))`);
  const header = (s, name) => s.page.locator(`.conv-header .header-name:has-text("${name}")`);
  const link = (s, url) => s.page.evaluate(u => Blazor.navigateTo(u), url);   // what a tapped notification or a sidebar entry does
  const press = (s, locator) => s.phone ? locator.tap() : locator.click();
  const openRoom = async (name, id, options = {}) => {
    const s = await open(options); s.phone = !!options.phone;
    await s.page.goto(BASE + '/chat');
    await s.page.waitForSelector('.room-item', { state: 'attached', timeout: 90000 });
    await s.page.waitForSelector('.offline-banner', { state: 'detached', timeout: 30000 });
    await s.page.locator('.tut-x').click({ timeout: 4000 }).catch(() => {});
    await press(s, row(s, name)); await shown(s, id, name);
    await s.page.locator('.tut-x').click({ timeout: 1500 }).catch(() => {});
    return s;
  };
  const shown = async (s, id, name) => {
    await eventually(async () => path(s) === `/chat/${id}` && await header(s, name).isVisible() && await s.page.locator('.messages > .msg').count() > 0, `${name} did not open (at ${path(s)})`);
    await s.page.waitForTimeout(1000);
  };

  // ── The microphone ──

  const mic = s => s.page.locator('button[aria-label="Record voice message"]');
  const sendVoice = s => s.page.locator('button[aria-label="Send voice message"]');
  const liveMics = s => s.page.evaluate(() => window.__mics.flatMap(x => x.getTracks()).filter(t => t.readyState === 'live').length);
  const given = s => s.page.evaluate(() => window.__mics.length);
  const askPermission = s => s.page.evaluate(() => { window.__gate = new Promise(r => window.__grant = r); });
  const grant = s => s.page.evaluate(() => { window.__grant(); window.__gate = null; });
  const startRecording = async s => { await press(s, mic(s)); await sendVoice(s).waitFor(); await s.page.waitForTimeout(800); assert.equal(await liveMics(s), 1, 'recording'); };
  const micsOff = async (s, what) => { await eventually(async () => await liveMics(s) === 0, `${what}: a microphone is still on`, 5000); };

  for (const phone of [false, true]) {
    const size = phone ? 'Phone' : 'Desktop';

    await run(`${size}: leaving the Chat page while recording turns the microphone off`, async () => {
      const s = await openRoom(RATNA_NAME, DM, { phone });
      await startRecording(s);
      await link(s, '/notifications'); await eventually(() => path(s) === '/notifications', 'left Chat');
      await micsOff(s, 'after leaving');
    });

    await run(`${size}: permission granted after the page was left: the microphone does not stay on`, async () => {
      const s = await openRoom(RATNA_NAME, DM, { phone });
      await askPermission(s); await press(s, mic(s)); await s.page.waitForTimeout(500);
      await link(s, '/notifications'); await eventually(() => path(s) === '/notifications', 'left Chat');
      await grant(s); await eventually(async () => await given(s) > 0, 'permission answered');
      await micsOff(s, 'after the late grant');
      assert.equal(await s.page.getByText('Microphone permission is required').count(), 0);
    });
  }

  await run('Two taps while the browser asks: no microphone is left over', async () => {
    const s = await openRoom(RATNA_NAME, DM);
    await askPermission(s); await mic(s).click(); await s.page.waitForTimeout(300); await mic(s).click(); await s.page.waitForTimeout(300);
    await grant(s); await sendVoice(s).waitFor(); await s.page.waitForTimeout(1000);
    await s.page.locator('button[aria-label="Discard recording"]').click();
    await micsOff(s, 'after cancelling the recording');
  });

  await run('Asked, left, came back and recorded again: only the new recording holds the microphone', async () => {
    const s = await openRoom(RATNA_NAME, DM);
    await askPermission(s); await mic(s).click(); await s.page.waitForTimeout(500);
    await link(s, '/notifications'); await eventually(() => path(s) === '/notifications', 'left Chat');
    await link(s, `/chat/${DM}`); await shown(s, DM, RATNA_NAME);
    await mic(s).click(); await s.page.waitForTimeout(500);
    await grant(s); await sendVoice(s).waitFor(); await s.page.waitForTimeout(1500);
    assert.equal(await liveMics(s), 1, 'exactly the recording on screen');
    await link(s, '/notifications'); await micsOff(s, 'after leaving again');
  });

  await run('Send pressed, another chat picked before the recorder finished: the voice message still goes out', async () => {
    const s = await openRoom(RATNA_NAME, DM);
    const before = await voices(DM);
    await startRecording(s);
    await s.page.evaluate(() => { const stop = MediaRecorder.prototype.stop; MediaRecorder.prototype.stop = function () { setTimeout(() => stop.call(this), 1500); }; });
    await sendVoice(s).click(); await s.page.waitForTimeout(100);
    await row(s, GROUP).click(); await shown(s, GRP, GROUP);
    await eventually(async () => await voices(DM) === before + 1, 'the recording was thrown away', 10000);
    await micsOff(s, 'after sending');
  });

  // ── Confirms raised from the info panel ──

  /// One real click (desktop) or tap (phone) on the dialog's confirm button, exactly where it is drawn.
  const answer = async s => {
    const yes = s.page.locator('.confirm-submit').last();
    await yes.waitFor(); await s.page.waitForTimeout(700);
    const r = await yes.boundingBox(), x = r.x + r.width / 2, y = r.y + r.height / 2;
    if (s.phone) await s.page.touchscreen.tap(x, y); else await s.page.mouse.click(x, y);
  };
  const openInfo = async (s, name) => { await press(s, header(s, name)); await s.page.locator('.chat-detail-panel.on').waitFor(); await s.page.waitForTimeout(400); };
  const sent = async (s, request, what) => { await eventually(() => s.asked.includes(request), `${what}: the first click did not answer the dialog`, 4000); };

  await run('Desktop: a private chat\'s info has no "Block contact", and opening it asks for no block list', async () => {
    const s = await openRoom(RATNA_NAME, DM);
    await openInfo(s, RATNA_NAME);
    await s.page.locator('.inset-action-row', { hasText: 'Clear my history' }).waitFor();
    assert.equal(await s.page.locator('.inset-action-row', { hasText: /block/i }).count(), 0);
    assert.deepEqual(s.asked.filter(a => /block/i.test(a)), []);
  });

  await run('Desktop: "Clear my history" is confirmed with one click', async () => {
    const s = await openRoom(RATNA_NAME, DM);
    s.stubs[`POST /api/chat/rooms/${DM}/clear-history`] = { body: {}, status: 200 };
    await openInfo(s, RATNA_NAME);
    await s.page.locator('.inset-action-row', { hasText: /clear/i }).click();
    await answer(s); await sent(s, `POST /api/chat/rooms/${DM}/clear-history`, 'clear history');
  });

  for (const phone of [false, true]) {
    const size = phone ? 'Phone' : 'Desktop';

    await run(`${size}: "Leave group" is confirmed with one ${phone ? 'tap' : 'click'}`, async () => {
      const s = await openRoom(CREW, crew, { phone });
      s.stubs[`DELETE /api/chat/rooms/${crew}/leave`] = { body: {}, status: 200 };
      await openInfo(s, CREW);
      await press(s, s.page.locator('.chat-detail-panel').getByText('Leave group', { exact: true }).first());
      await answer(s); await sent(s, `DELETE /api/chat/rooms/${crew}/leave`, 'leave');
    });

    await run(`${size}: archiving from Group settings is confirmed with one ${phone ? 'tap' : 'click'}`, async () => {
      const s = await openRoom(CREW, crew, { phone });
      s.stubs[`POST /api/chat/rooms/${crew}/archive`] = { body: {}, status: 200 };
      await openInfo(s, CREW);
      await press(s, s.page.locator('.chat-detail-panel').locator('.inset-action-row, .ph-row').filter({ hasText: 'Group settings' }).first());
      await press(s, s.page.locator('.chat-detail-panel .gs-danger-row button', { hasText: 'Archive' }));
      await answer(s); await sent(s, `POST /api/chat/rooms/${crew}/archive`, 'archive');
    });
  }

  // The microphone is granted, then the recorder itself fails: nothing is recording, so nothing may keep the microphone.
  for (const [phone, how] of [[false, 'cannot be created'], [true, 'cannot start']])
    await run(`${phone ? 'Phone' : 'Desktop'}: the recorder ${how}: the granted microphone is switched off`, async () => {
      const s = await openRoom(RATNA_NAME, DM, { phone });
      await s.page.evaluate(constructing => {
        if (constructing) window.MediaRecorder = function () { throw new Error('no recorder'); };
        else MediaRecorder.prototype.start = () => { throw new Error('cannot start'); };
      }, !phone);
      await press(s, mic(s));
      await eventually(async () => await given(s) === 1, 'the microphone was granted');
      await micsOff(s, 'after the recorder failed');
      assert.equal(await sendVoice(s).count(), 0, 'not recording');
    });

  // ── Every other way out ──

  const toast = (s, text) => s.page.locator('.toast, [role=status], [role=alert]').filter({ hasText: text }).first();
  const discarded = s => toast(s, 'Recording discarded').waitFor({ timeout: 5000 });

  await run('Reloading the tab: the track has ended before the page goes', async () => {
    const s = await openRoom(RATNA_NAME, DM);
    await startRecording(s);
    // Registered after the app's own handlers, so it sees what they left behind.
    await s.page.evaluate(() => addEventListener('pagehide', () => sessionStorage.setItem('mics-at-exit', window.__mics.flatMap(x => x.getTracks()).map(t => t.readyState).join(','))));
    await s.page.reload(); await s.page.waitForSelector('.room-item', { state: 'attached', timeout: 90000 });
    assert.equal(await s.page.evaluate(() => sessionStorage.getItem('mics-at-exit')), 'ended');
  });

  await run('Signing out: the track ends at once, not after the server has answered', async () => {
    const s = await openRoom(RATNA_NAME, DM);
    await startRecording(s);
    // Sign-out talks to the server several times first; keep the first of those waiting.
    const slow = [hold(s, 'POST /api/presence/leave'), hold(s, 'POST /api/auth/logout')];
    s.stubs['POST /api/presence/leave'] = s.stubs['POST /api/auth/logout'] = { body: {}, status: 200 };
    await s.page.locator('.me-btn, .sb-user, [aria-haspopup="menu"]', { hasText: ME.name }).first().click();
    await s.page.getByRole('menuitem', { name: 'Sign out' }).click();
    await micsOff(s, 'signing out');
    assert.equal(await s.page.evaluate(() => window.__mics[0].getTracks()[0].readyState), 'ended');
    for (const h of slow) h.done();
  });

  for (const phone of [false, true])
    await run(`${phone ? 'Phone' : 'Desktop'}: signing out still works when the microphone call fails`, async () => {
      const s = await openRoom(RATNA_NAME, DM, { phone });
      s.stubs['POST /api/presence/leave'] = s.stubs['POST /api/auth/logout'] = { body: {}, status: 200 };
      // Fails on the first call only: the one made by Sign out (the page's own exit handler calls it again later).
      await s.page.evaluate(() => { ipop.cancelAudioRecord = () => { ipop.cancelAudioRecord = () => {}; throw new Error('no recorder'); }; });
      // With service workers blocked the push unsubscribe before a desktop sign-out never resolves; answer it here.
      await s.page.evaluate(() => { for (const k of Object.keys(window.ipopPush || {})) if (typeof ipopPush[k] === 'function') ipopPush[k] = async () => null; });
      // The stubbed refresh signs the reloaded app straight back in, so remember that it went to the sign-in page.
      const went = []; s.page.on('framenavigated', f => went.push(new URL(f.url()).pathname));
      if (phone) { await link(s, '/settings'); await s.page.getByText('Sign out', { exact: true }).first().tap(); }
      else {
        await s.page.locator('.me-btn, .sb-user, [aria-haspopup="menu"]', { hasText: ME.name }).first().click();
        await s.page.getByRole('menuitem', { name: 'Sign out' }).click();
      }
      await eventually(() => went.includes('/login'), 'did not sign out', 20000);
    });

  await run('Another tab takes over (this one locks): the track ends', async () => {
    const s = await openRoom(RATNA_NAME, DM);
    await startRecording(s);
    const other = await s.ctx.newPage(); await s.wire(other);
    await other.goto(BASE + '/chat');
    await micsOff(s, 'after the other tab took over');
  });

  for (const phone of [false, true])
    await run(`${phone ? 'Phone' : 'Desktop'}: an incoming call ends the track and says the recording was discarded`, async () => {
      const s = await openRoom(RATNA_NAME, DM, { phone, calls: true });
      await eventually(() => !!s.callHub, 'the call hub connected'); await s.page.waitForTimeout(500);
      await startRecording(s);
      const who = (user, status) => ({ userId: user.id, nik: null, name: user.name, status, isMuted: false, isScreenSharing: false, leftAt: null });
      s.callHub.send(JSON.stringify({ type: 1, target: 'callStateChanged', arguments: [{ id: crypto.randomUUID(), kind: 'user', status: 'ringing', token: null, creatorId: RATNA.id,
        startedAt: new Date().toISOString(), establishedAt: null, endedAt: null, quality: null, participants: [who(RATNA, 'accepted'), who(ME, 'invited')] }] }) + '\x1e');
      await micsOff(s, 'when the call rang'); await discarded(s);
    });

  await run('Placing a call from the chat ends the track', async () => {
    const s = await openRoom(RATNA_NAME, DM);
    await startRecording(s);
    await s.page.locator('.conv-header button[aria-label="Start call"]').click();
    await eventually(async () => (await s.page.evaluate(() => window.__mics[0].getTracks()[0].readyState)) === 'ended', 'the recording track is still live', 5000);
    await discarded(s);
  });

  await run('Send pressed, then the page left before the recorder finished: the voice message still arrives', async () => {
    const s = await openRoom(RATNA_NAME, DM);
    const before = await voices(DM);
    await startRecording(s);
    await s.page.evaluate(() => { const stop = MediaRecorder.prototype.stop; MediaRecorder.prototype.stop = function () { setTimeout(() => stop.call(this), 1500); }; });
    await sendVoice(s).click(); await s.page.waitForTimeout(100);
    await link(s, '/notifications'); await eventually(() => path(s) === '/notifications', 'left Chat');
    await eventually(async () => await voices(DM) === before + 1, 'the sent recording was lost', 10000);
    await micsOff(s, 'after sending');
  });

  // ── "Recording discarded" ──

  for (const [phone, theme] of [[false, 'light'], [true, 'dark']]) {
    const size = `${phone ? 'Phone' : 'Desktop'} (${theme})`;

    await run(`${size}: picking another chat or leaving the page says "Recording discarded"; the trash button does not`, async () => {
      const s = await openRoom(RATNA_NAME, DM, { phone, theme });
      await startRecording(s);
      await s.page.locator('button[aria-label="Discard recording"]').click(); await micsOff(s, 'trash');
      await s.page.waitForTimeout(500);
      assert.equal(await toast(s, 'Recording discarded').count(), 0, 'the user threw it away: nothing to report');
      await press(s, mic(s)); await sendVoice(s).waitFor();
      await link(s, `/chat/${GRP}`); await discarded(s); await micsOff(s, 'another chat');
      await eventually(async () => await toast(s, 'Recording discarded').count() === 0, 'the toast goes', 10000);
      await press(s, mic(s)); await sendVoice(s).waitFor(); await s.page.waitForTimeout(500);
      await link(s, '/notifications'); await discarded(s); await micsOff(s, 'another module');
    });

    await run(`${size}: the first Escape drops only the recording; the reply and the panel stay`, async () => {
      const s = await openRoom(RATNA_NAME, DM, { phone, theme });
      await api('POST', `/api/chat/rooms/${DM}/messages`, { content: 'answer me', type: 'text', idempotencyKey: crypto.randomUUID() });
      const message = s.page.locator('.messages > .msg', { has: s.page.locator('.message-text', { hasText: 'answer me' }) }).last();
      await message.scrollIntoViewIfNeeded(); await s.page.waitForTimeout(700);
      if (phone) {   // a long press opens the actions on a phone
        const b = await message.locator('.bubble').first().boundingBox(), cdp = await s.ctx.newCDPSession(s.page);
        await cdp.send('Input.dispatchTouchEvent', { type: 'touchStart', touchPoints: [{ x: b.x + b.width / 2, y: b.y + b.height / 2 }] });
        await s.page.waitForTimeout(700);
        await cdp.send('Input.dispatchTouchEvent', { type: 'touchEnd', touchPoints: [] });
        await s.page.locator('.m-chat-acts').waitFor(); await s.page.waitForTimeout(1000);   // ph-kit swallows the click after a long press
        await s.page.locator('.m-chat-amenu [role=menuitem]', { hasText: 'Reply' }).click();
      } else {
        await message.locator('.bubble').first().click({ button: 'right' });
        await s.page.locator('.ctx-menu button', { hasText: 'Reply' }).first().click();
      }
      const reply = s.page.locator('.reply-bar').first(); await reply.waitFor();
      await press(s, mic(s)); await sendVoice(s).waitFor(); await s.page.waitForTimeout(500);
      await s.page.keyboard.press('Escape');
      await micsOff(s, 'Escape'); await discarded(s);
      await s.page.waitForTimeout(400);
      assert.ok(await reply.isVisible(), 'the reply survived the first Escape');
      await s.page.keyboard.press('Escape'); await reply.waitFor({ state: 'detached' });   // the next one is the reply's
      await press(s, mic(s)); await sendVoice(s).waitFor(); await s.page.waitForTimeout(500);
      await openInfo(s, RATNA_NAME);
      await s.page.keyboard.press('Escape'); await micsOff(s, 'Escape with the panel open');
      await s.page.waitForTimeout(400);
      assert.equal(await s.page.locator('.chat-detail-panel.on').count(), 1, 'the panel survived the first Escape');
      await s.page.keyboard.press('Escape'); await s.page.locator('.chat-detail-panel.on').waitFor({ state: 'detached' });
    });
  }

  // ── A voice message the server does not take ──

  const bar = s => s.page.locator('.upload-error', { hasText: "Couldn't send the voice message" });
  for (const [phone, theme] of [[false, 'light'], [false, 'dark'], [true, 'light'], [true, 'dark']])
    await run(`${phone ? 'Phone' : 'Desktop'} (${theme}): a refused voice message is kept with "Try again" and sent once`, async () => {
      const s = await openRoom(RATNA_NAME, DM, { phone, theme });
      const before = await voices(DM);
      s.stubs['POST /api/chat/attachments/upload'] = { body: { code: 'storage_unavailable' }, status: 503 };
      await startRecording(s); await press(s, sendVoice(s));
      await bar(s).waitFor({ timeout: 8000 });
      if (process.env.OUT) await s.page.screenshot({ path: `${process.env.OUT}/voice-failed-${phone ? 'phone' : 'desktop'}-${theme}.png` });
      // Kept through another chat and another module.
      await link(s, `/chat/${GRP}`); await shown(s, GRP, GROUP);
      assert.equal(await bar(s).count(), 0, 'not offered in another chat');
      await link(s, '/notifications'); await eventually(() => path(s) === '/notifications', 'left Chat');
      await link(s, `/chat/${DM}`); await shown(s, DM, RATNA_NAME);
      await bar(s).waitFor();
      delete s.stubs['POST /api/chat/attachments/upload'];
      const again = hold(s, 'POST /api/chat/attachments/upload');
      const retry = bar(s).getByRole('button', { name: 'Try again' });
      await press(s, retry); await again.wanted();
      // A second tap while it is on its way: the button is disabled by then, so give up on it quickly.
      await (phone ? retry.tap({ timeout: 1500 }) : retry.click({ timeout: 1500 })).catch(() => {});
      await s.page.waitForTimeout(500);
      assert.equal(s.asked.filter(a => a === 'POST /api/chat/attachments/upload').length, 2, 'the refused one and one retry');
      await again.release();
      await bar(s).waitFor({ state: 'detached' });
      await eventually(async () => await voices(DM) === before + 1, 'the recording was sent');
      await s.page.waitForTimeout(1000); assert.equal(await voices(DM), before + 1, 'sent once');
    });

  await run('A refused voice message can be discarded', async () => {
    const s = await openRoom(RATNA_NAME, DM);
    s.stubs['POST /api/chat/attachments/upload'] = { body: { code: 'storage_unavailable' }, status: 503 };
    await startRecording(s); await sendVoice(s).click(); await bar(s).waitFor({ timeout: 8000 });
    await bar(s).getByRole('button', { name: 'Discard voice message' }).click();
    await bar(s).waitFor({ state: 'detached' });
    await link(s, `/chat/${GRP}`); await shown(s, GRP, GROUP); await link(s, `/chat/${DM}`); await shown(s, DM, RATNA_NAME);
    assert.equal(await bar(s).count(), 0);
  });

  // ── The other dialogs raised from the panel ──

  await run('Desktop: "Remove member" from the panel is confirmed with one click', async () => {
    const s = await openRoom(CREW, crew);
    s.stubs[`DELETE /api/chat/rooms/${crew}/members/${BUDI.id}`] = { body: {}, status: 200 };
    await openInfo(s, CREW);
    await s.page.locator('.chat-detail-panel .inset-see-all, .chat-detail-panel .hero-btn[aria-label="View members"]').first().click();
    await s.page.locator(`.chat-detail-panel button[aria-label="Manage ${BUDI.name}"]`).first().click();
    await s.page.locator('.member-menu button', { hasText: 'Remove from group' }).click();
    await answer(s); await sent(s, `DELETE /api/chat/rooms/${crew}/members/${BUDI.id}`, 'remove member');
  });

  await run('Desktop: an event opened from the panel closes on a click outside, and the panel stays', async () => {
    const s = await openRoom(CREW, crew);
    s.stubs[`GET /api/meetings/room/${crew}`] = { body: [{ id: crypto.randomUUID(), title: 'Panel Meeting', startAt: new Date(Date.now() + 864e5).toISOString(), endAt: new Date(Date.now() + 90e6).toISOString(), type: 'meeting' }], status: 200 };
    await openInfo(s, CREW);
    await s.page.locator('.chat-detail-panel .inset-sec-header:has-text("Events") .inset-see-all').click();
    await s.page.locator('.chat-detail-panel').getByText('Panel Meeting').first().click();
    const modal = s.page.locator('.event-modal'); await modal.waitFor(); await s.page.waitForTimeout(500);
    await s.page.mouse.click(1300, 200);                                   // outside the dialog, over the panel
    await modal.waitFor({ state: 'detached', timeout: 4000 });
    assert.equal(await s.page.locator('.chat-detail-panel.on').count(), 1, 'the panel stays');
  });

  // ── Review nit ──

  await run('A forward that finishes late does not close the forward dialog of the next chat', async () => {
    const s = await openRoom(GROUP, GRP);
    const mine = (await api('GET', `/api/chat/rooms/${GRP}/messages?pageSize=50`)).items.find(m => m.content === 'Line 2 report is ready.');
    const forward = hold(s, `POST /api/chat/rooms/${GRP}/messages/${mine.id}/forward`);
    s.stubs[forward.key] = { body: {}, status: 200 };
    const dialog = s.page.locator('.forward-room-item');
    const openForward = async text => { await s.page.locator('.messages > .msg', { hasText: text }).first().locator('.bubble').first().click({ button: 'right' });
      await s.page.locator('.ctx-menu button', { hasText: 'Forward' }).click(); await dialog.first().waitFor(); };
    await openForward('Line 2 report is ready.');
    await dialog.filter({ hasText: CREW }).first().click(); await forward.wanted();
    await link(s, `/chat/${DM}`); await shown(s, DM, RATNA_NAME);
    await openForward('Morning!');
    await forward.release();
    assert.ok(await dialog.first().isVisible(), 'the dialog of the chat on screen was closed');
  });

  await browser.close();
  if (errors.length) console.log('page errors:\n  ' + errors.join('\n  '));
  console.log(failed.length ? `${failed.length} failed` : 'all passed');
  process.exit(failed.length || errors.length ? 1 : 0);
})();
