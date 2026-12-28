// Notifier popup › chat (BIGIS #162, mockup "Chat notification popup: before vs after"). Three jobs, split out of
// popup-loaders.js / popup.js so those stay small:
//  1. the chat loader: the card lists ONLY messages from other people that are still unread (never "You", never
//     history already read), at most 3, then "+N more unread messages";
//  2. "+N other chats": the other conversations that wait behind the one card (sent by PopupManager), a clickable
//     summary row that expands to Open chat / Mark as read per chat;
//  3. auto-hide: the card closes by itself after ~8 s and pauses while hovered, focused, replying or hidden.
// Rules 1 and 3 (and "read elsewhere = dismiss") are for the AUTOMATIC card, a message that just arrived. A window the
// person opened themselves (clicked in the Notifications panel / Inbox: `ctx.manual`) shows the last messages of the
// room, read or not, with every button, and stays until they close it or act on it: nothing dismisses it.
// Chat is also marked read on the chat itself (POST api/chat/rooms/{id}/read) so the badge and popup on the web follow.
(function () {
  const { esc } = window.app;
  const MAX_SHOWN = 3;
  // My own message / member, by user id when the payload has one, else by NIK (who.js; the server may stop sending NIKs).
  const ownMsg = (x, me) => window.who.isMe(x.senderId, x.senderNik, me);
  const num = v => (typeof v === 'number' && Number.isFinite(v) ? v : undefined);

  // Which of the fetched messages are still unread for me. `unread` = the room's UnreadCount from the room list
  // (messages from others after my read position); without it, what others wrote after my last own message.
  // Returns the (up to 3) newest unread ones oldest-first, the total unread and how many are not shown.
  function pick(items, me, unread) {
    const live = (items || []).filter(x => x && x.type !== 'system' && !x.threadParentId)
      .slice().sort((a, b) => (new Date(a.createdAt) - new Date(b.createdAt)));
    const others = live.filter(x => !ownMsg(x, me));
    let pool;
    if (unread !== undefined) pool = unread > 0 ? others.slice(-unread) : [];
    else {
      let lastOwn = -1;
      live.forEach((x, i) => { if (ownMsg(x, me)) lastOwn = i; });
      pool = live.slice(lastOwn + 1).filter(x => !ownMsg(x, me));
    }
    const gone = pool.filter(x => x.isDeleted).length; // counted by the room list, but nothing left to show
    const visible = pool.filter(x => !x.isDeleted);
    const total = unread !== undefined ? Math.max(visible.length, unread - gone) : visible.length;
    const shown = visible.slice(-MAX_SHOWN);
    return { shown, total, more: Math.max(0, total - shown.length) };
  }

  // The last (up to 3) messages of the room, oldest first, read or not, from either side (my own say "You"): what a
  // window opened by hand shows. Deleted / system messages and thread replies never show.
  function pickLast(items) {
    const live = (items || []).filter(x => x && x.type !== 'system' && !x.threadParentId && !x.isDeleted)
      .slice().sort((a, b) => (new Date(a.createdAt) - new Date(b.createdAt)));
    return live.slice(-MAX_SHOWN);
  }

  // Both room lists (direct + groups) keyed by room id: UnreadCount, name and last message of every conversation.
  // null when neither list could be read (the caller then does not know the unread count).
  // Cached for a few seconds at module level (maxAge ms; 0 = always ask, and the answer is kept for the next caller): the
  // loader needs a fresh unread count (a message just arrived), the "+N other chats" strip can reuse it.
  let cache = null;
  function roomMap(api, maxAge) {
    if (maxAge > 0 && cache && Date.now() - cache.at < maxAge) return cache.promise;
    const promise = fetchRooms(api), mine = { at: Date.now(), promise };
    cache = mine;
    const drop = () => { if (cache === mine) cache = null; };
    promise.then(m => { if (m === null) drop(); }, drop);
    return promise;
  }
  async function fetchRooms(api) {
    const lists = await Promise.all(['direct', 'groups'].map(t => api('GET', `api/chat/rooms?tab=${t}&page=1&pageSize=100`)));
    if (!lists.some(r => r && r.ok)) return null;
    const map = new Map();
    for (const r of lists) for (const x of (r && r.ok && (r.json?.items || r.json?.Items)) || []) map.set(String(x.id).toLowerCase(), x);
    return map;
  }
  const unreadOf = x => num(x && (x.unreadCount ?? x.UnreadCount));

  // Reading a chat from the popup: the notification row (read-by-target) and, when the person explicitly read it
  // (Mark as read, Reply), the chat itself (POST /api/chat/rooms/{id}/read: moves LastReadMessageAt, so the web badge
  // and popup follow). Open chat leaves the chat's own read position to the web page (it marks read once visible and
  // focused). A room I'm no longer in (403/404) is not a failure.
  function readRoom(api, room, explicit) {
    const calls = [api('POST', 'api/notifications/v1/read-by-target', { kind: 'chat', id: room })];
    if (explicit) calls.push(api('POST', `api/chat/rooms/${room}/read`).then(r => (r.status === 403 || r.status === 404 ? { ok: true } : r)));
    return Promise.all(calls);
  }

  // The card of a LIVE chat toast has an id the app made up (N.synthetic; no toast carries the request id), so the
  // server answers 404 to it: snooze / read act on the conversation's real inbox row of the same kind instead. A row
  // snoozed earlier is listed apart. null = no row (yet) or iPop unreachable.
  async function rowId(api, n) {
    if (!n.synthetic) return n.id;
    for (const status of ['unread', 'snoozed']) {
      const r = await api('GET', `api/notifications/v1/inbox?page=1&pageSize=100&type=chat&status=${status}&summary=false`);
      const row = r.ok && (r.json?.items || []).find(x => x.eventType === n.eventType && x.targetUrl === n.targetUrl);
      if (row) return row.id;
    }
    return null;
  }

  // Snooze on a chat popup = mute that room for 1 hour on every device, as on the web. extendOnly: a longer mute stays
  // (applied:false, still a success). The conversation's inbox row is hidden for the same hour; the mute stands even
  // when there is no row. false = the room could not be muted. again = bring the card back after the hour (not when
  // the room stays muted for longer).
  async function snoozeChat(api, n, room, until) {
    const muted = await api('POST', `api/chat/rooms/${room}/mute`, { duration: '1h', extendOnly: true });
    if (!muted.ok || muted.json?.success === false) return false;
    const id = await rowId(api, n);
    if (id) await api('POST', `api/notifications/v1/notifications/${id}/snooze`, { until });
    const again = muted.json?.applied !== false;
    return { text: again ? 'Chat muted for 1 hour' : 'Chat is already muted for longer', again };
  }

  function make(ctx) {
    const { N, view, NIK, UID, api, id, G, openIPop, openTool, readTool, snoozeTool, closeOut, saveRead } = ctx;
    const manual = !!ctx.manual, me = { nik: NIK, userId: UID };
    return async function chat() {
      const room = id(new RegExp('^/chat/' + G));
      if (!room) return false;
      const markChat = explicit => readRoom(api, room, explicit);
      view.tools = [openTool('Open chat', null, true), readTool];
      const [r, map] = await Promise.all([api('GET', `api/chat/rooms/${room}/messages?page=1&pageSize=20`), roomMap(api)]);
      const items = (r.ok && (r.json?.items || r.json?.Items)) || [];
      const unread = map ? unreadOf(map.get(room.toLowerCase())) : undefined;
      const one = (x, mine) => `<div class="msg-it sel ${mine ? 'me' : ''}"><b>${esc(mine ? 'You' : x.senderName)}</b><small>${esc(timeShort(x.createdAt))}</small><p>${esc(app.plainChat(x.content, x.type) || (x.attachments?.length ? '📎 ' + x.attachments.map(a => a.fileName).join(', ') : ''))}</p></div>`;
      const filesOf = list => list.flatMap(x => (x.attachments || []).map(a => ({ name: a.fileName, path: `api/chat/attachments/${a.id}/download`, size: a.fileSize, from: 'Chat · ' + (x.senderName || '') })));
      const whoOf = them => ({ name: them.senderName, sub: N.leader ? (N.leader === 'VIP' ? 'VIP' : 'Your leader · ' + N.leader) : N.title });
      if (manual) {
        // Opened by hand: the last messages whatever their read state, never dismissed; the "unread" chip only when there is any.
        const last = pickLast(items), them = last.filter(x => !ownMsg(x, me)).slice(-1)[0];
        if (them) view.who = whoOf(them);
        if (last.length) { view.body = `<div class="msg-list">${last.map(x => one(x, ownMsg(x, me))).join('')}</div>`; view.files = filesOf(last); }
        if (unread > 0) view.unread = unread;
      } else if (items.length || unread !== undefined) {
        const p = pick(items, me, unread);
        // Read somewhere else before the card even loaded: nothing to show (an emergency always stays).
        if (unread === 0 && N.eventType !== 'chat.emergency' && !N.again) view.dismiss = true; // brought back after a snooze: it stays
        if (p.shown.length) {
          view.who = whoOf(p.shown[p.shown.length - 1]);
          const more = p.more ? `<div class="more-unread"><b>+${p.more} more unread message${p.more > 1 ? 's' : ''}</b><span>Unread only</span></div>` : '';
          view.body = `<div class="msg-list">${p.shown.map(x => one(x, false)).join('')}</div>${more}`;
          view.files = filesOf(p.shown);
          view.unread = p.total;
        }
      }
      // A reply quotes the newest message from someone else: the one this window is about (web: Reply on that message).
      const quote = items.filter(x => !x.isDeleted && x.type !== 'system' && !ownMsg(x, me))
        .sort((a, b) => new Date(a.createdAt) - new Date(b.createdAt)).slice(-1)[0]?.id;
      // Full layout: the conversation (more of it), the room's name/members/presence, the other person's department.
      view.src = { kind: 'chat', items, room: null, dept: null };
      const allFiles = list => list.filter(x => !x.isDeleted && x.type !== 'system').sort((a, b) => new Date(a.createdAt) - new Date(b.createdAt))
        .flatMap(x => (x.attachments || []).map(a => ({ name: a.fileName, path: `api/chat/attachments/${a.id}/download`, size: a.fileSize, from: 'Chat · ' + (x.senderName || '') })));
      view.fullFiles = allFiles(items);
      view.extras = async () => {
        const [more, rm] = await Promise.all([api('GET', `api/chat/rooms/${room}/messages?page=1&pageSize=30`), api('GET', `api/chat/rooms/${room}`)]);
        const list = (more.ok && (more.json?.items || more.json?.Items)) || null;
        if (list && list.length) { view.src.items = list; view.fullFiles = allFiles(list); }
        if (rm.ok && rm.json) {
          view.src.room = rm.json;
          const other = rm.json.type === 'dm' ? (rm.json.members || []).find(m => !window.who.isMe(m.userId, m.nik, me)) : null;
          if (other) view.src.dept = await ctx.departmentOf(other.userId, other.name);
        }
      };
      view.fa = {
        open: async () => { openIPop(N.targetUrl); await markChat(false); closeOut('open'); },
        read: async b => saveRead(b, () => markChat(true)),
      };
      view.reply = { rich: false, placeholder: 'Reply…', hint: 'Sent to the chat' };
      view.send = async text => {
        const res = await api('POST', `api/chat/rooms/${room}/messages`, { content: text, idempotencyKey: crypto.randomUUID(), ...(quote ? { replyToId: quote } : {}) });
        if (res.ok) { await markChat(true); return null; }
        return res.json?.message || "Couldn't send the reply. Open the chat to try again.";
      };
      view.done = 'Reply sent';
      view.tools = [
        { label: IC('reply') + 'Reply', cls: 'p', reply: true },
        { label: IC('arrow-up-right') + 'Open chat', run: async () => { openIPop(N.targetUrl); await markChat(false); closeOut('open'); } },
        { label: IC('check') + 'Mark as read', run: async b => saveRead(b, () => markChat(true)) },
        ...(N.tier === 'act' || manual ? [snoozeTool(false)] : []),
      ];
    };
  }

  // ── auto-hide: counts down `ms`, but only while nothing holds it (hover, reply, focus, hidden window…) ──
  // timers is injectable for tests. onTick(leftMs, held) draws the bar; onExpire runs once.
  function autoHide({ ms, onExpire, onTick, timers }) {
    const T = timers || { setInterval: (f, n) => setInterval(f, n), clearInterval: h => clearInterval(h), now: () => Date.now() };
    const holds = new Set();
    let left = ms, last = T.now(), handle = null, done = false;
    const tick = () => {
      const now = T.now();
      if (!holds.size) left -= now - last;
      last = now;
      if (onTick) onTick(Math.max(0, left), holds.size > 0);
      if (left <= 0 && !done) { done = true; stop(); if (onExpire) onExpire(); }
    };
    function stop() { if (handle !== null) { T.clearInterval(handle); handle = null; } }
    handle = T.setInterval(tick, 100);
    return {
      // reason: 'hover' | 'reply' | 'focus' | 'hidden' | 'menu'…; each is released by its own resume.
      hold(reason) { tick(); holds.add(reason); if (onTick) onTick(Math.max(0, left), true); },
      // reset = start the whole count again (leaving a reply: the person just did something, give them the full time).
      release(reason, reset) { tick(); holds.delete(reason); if (reset) left = ms; last = T.now(); if (onTick) onTick(Math.max(0, left), holds.size > 0); },
      holds: () => [...holds],
      left: () => Math.max(0, left),
      expired: () => done,
      stop,
    };
  }

  // The thin bar + "Auto-hide 8 s · Paused on hover  5.1 s left" under the buttons (mockup).
  const holdText = h => h.includes('reply') ? 'Paused while you reply' : h.includes('hover') ? 'Paused on hover' : 'Paused';
  const ahHtml = ms => `<div class="ah" aria-hidden="true"><div class="ah-r"><span class="ah-t">Auto-hide ${Math.round(ms / 1000)}s</span><span class="ah-l"></span></div><i class="ah-bar"><b></b></i></div>`;
  function drawBar(box, ms, left, holds) {
    const el = box.querySelector('.ah'); if (!el) return;
    el.classList.toggle('held', holds.length > 0);
    el.querySelector('.ah-t').textContent = holds.length ? `Auto-hide ${Math.round(ms / 1000)}s · ${holdText(holds)}` : `Auto-hide ${Math.round(ms / 1000)}s`;
    el.querySelector('.ah-l').textContent = (left / 1000).toFixed(1) + 's left';
    el.querySelector('.ah-bar b').style.transform = `scaleX(${Math.max(0, Math.min(1, left / ms))})`;
  }

  // Wire hover / focus / visibility holds of one drawn card to the controller (called after every draw of the card).
  function bindAutoHide(ah, box, ms) {
    box.insertAdjacentHTML('beforeend', ahHtml(ms));
    const bar = () => drawBar(box, ms, ah.left(), ah.holds());
    box.addEventListener('mouseenter', () => ah.hold('hover'));
    box.addEventListener('mouseleave', () => ah.release('hover'));
    box.addEventListener('focusin', e => { if (e.target.closest && e.target.closest('.ed')) ah.hold('reply'); });
    // The card was drawn again (after load, theme, minimise): the hold state of the OLD card must not linger, so the
    // holds follow what this card says now (the mouse is over it / a reply is open), not only get added to.
    if (box.matches(':hover')) ah.hold('hover'); else ah.release('hover');
    if (box.classList.contains('replying')) ah.hold('reply'); else ah.release('reply');
    bar();
  }

  // ── "+N other chats" ──
  const initials = s => String(s || '?').trim().split(/\s+/).slice(0, 2).map(w => w[0]).join('').toUpperCase() || '?';
  const roomOfUrl = u => (String(u || '').match(/^\/chat\/([0-9a-fA-F-]{36})/) || [])[1];
  function stripHtml(others, counts) {
    if (!others || !others.length) return '';
    const rows = others.map(o => {
      const room = roomOfUrl(o.url), info = counts && room ? counts.get(room.toLowerCase()) : null;
      const n = info ? unreadOf(info) : undefined;
      const name = (info && (info.name || info.recipientName)) || o.title;
      return { o, name, n };
    });
    const total = rows.reduce((s, r) => s + (r.n || 0), 0), urgent = rows.filter(r => r.o.emergency).length;
    const names = rows.slice(0, 2).map(r => r.name).join(', ') + (rows.length > 2 ? '…' : '');
    return `<button type="button" class="oth-bar ${urgent ? 'urgent' : ''}" data-oth-toggle aria-expanded="false">${IC('messages-square')}<b>+${rows.length} other chat${rows.length > 1 ? 's' : ''}</b><span class="oth-n">${esc(names)}</span>${urgent ? `<em class="oth-em">${urgent} emergency</em>` : ''}${total ? `<em>${total} unread</em>` : ''}${IC('chevron-down')}</button>`
      + `<div class="oth-list" hidden><div class="oth-hd"><b>Other unread chats (${rows.length})</b><button type="button" class="oth-x" data-oth-toggle>Collapse</button></div>`
      + rows.map(r => `<div class="oth-row" data-url="${esc(r.o.url)}"><span class="oth-av">${esc(initials(r.name))}</span><span class="oth-tx"><b>${esc(r.name)}${r.o.emergency ? '<em class="oth-em">Emergency</em>' : ''}${r.n ? `<em>${r.n} unread</em>` : ''}<small>${esc(timeShort(r.o.at))}</small></b><span>${esc(app.plainChat(r.o.body))}</span></span>`
        + `<span class="oth-a"><button type="button" data-oth-open>${IC('arrow-up-right')}Open chat</button><button type="button" data-oth-read>${IC('check')}Mark as read</button></span></div>`).join('')
      + `</div>`;
  }

  // env: { api, post, openIPop, snack, getOthers() }. Draws the strip into the card's [data-oth].
  let countsMap = null;
  async function drawOthers(box, env) {
    const host = box.querySelector('[data-oth]'); if (!host) return;
    const paint = () => {
      const others = env.getOthers(), l = host.querySelector('.oth-list');
      const open = !!l && !l.hidden;
      host.innerHTML = stripHtml(others, countsMap);
      host.classList.toggle('has', others.length > 0);
      if (open && others.length) setOpen(host, true);
      if (window.icons) window.icons();
    };
    paint();
    // Unread counts per chat (the list itself only needs what the notices already carry): the room lists are cached for 4 s.
    if (!env.getOthers().length) return;
    try { countsMap = (await roomMap(env.api, 4000)) || countsMap; } catch { }
    if (document.body.contains(host)) paint();
  }
  function setOpen(host, on) {
    const l = host.querySelector('.oth-list'), b = host.querySelector('.oth-bar'); if (!l || !b) return;
    l.hidden = !on; b.setAttribute('aria-expanded', String(on)); b.classList.toggle('on', on);
  }
  function wireOthers(box, env) {
    const host = box.querySelector('[data-oth]'); if (!host) return;
    host.addEventListener('click', async e => {
      const t = e.target.closest('button'); if (!t) return;
      if (t.hasAttribute('data-oth-toggle')) { const l = host.querySelector('.oth-list'); return setOpen(host, !!l && l.hidden); }
      const row = t.closest('.oth-row'); if (!row) return;
      const url = row.dataset.url, room = roomOfUrl(url);
      if (!room) return;
      t.disabled = true;
      if (t.hasAttribute('data-oth-open')) { env.openIPop(url); await readRoom(env.api, room, false); }
      else { const res = await readRoom(env.api, room, true); if (!res.every(r => r && r.ok)) { t.disabled = false; return env.snack("Couldn't mark it as read. Try again."); } }
      env.post({ type: 'dropChat', url });
    });
  }

  window.popupChat = { pick, pickLast, roomMap, readRoom, roomOfUrl, rowId, snoozeChat, make, autoHide, bindAutoHide, drawOthers, wireOthers, stripHtml, drawBar };
})();
