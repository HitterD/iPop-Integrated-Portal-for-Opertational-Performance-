// One notification window (mockup v2) or card (mockup v1). Loads the detail from iPop by the notification's target
// and offers the module's quick actions; anything bigger opens iPop (already signed in there in the browser).
(function () {
  const { api, image, esc, post, snack } = window.app;
  // popup-frame.js (mail HTML, NAS links, picture viewer) and popup-loaders.js (per module) load before this file.
  const mailFrame = (...a) => window.popupFrame.mailFrame(...a), nasMenu = (...a) => window.popupFrame.nasMenu(...a), viewer = (...a) => window.popupFrame.viewer(...a);
  const G = '([0-9a-fA-F-]{36})';
  let N, STYLE, ME, NIK, UID, MORE = 0, PENDING = null, CTX = null, root, view = {}, drawn = false, loaded = false, rang = false;
  // Chat cards (BIGIS #162, popup-chat.js): AUTOHIDE = ms until the card closes itself (0 = never), OTHERS = the other chats waiting behind it, ah = the countdown.
  let AUTOHIDE = 0, OTHERS = [], ah = null, hiddenWired = false;
  // MANUAL: the person opened this window themselves (Notifications panel / Inbox): never dismissed or auto-hidden for them.
  let MANUAL = false;
  // Maximised (1.5.1, mockup priority.html screen 7): the window becomes what was sent — one layout per source
  // (popup-full.js) from the same real data the loaders fetch (view.src). Restoring goes back to the 440×560 card.
  const isMax = () => document.documentElement.classList.contains('max');

  app.on('notice', m => { const prev = N; N = m.notice; STYLE = m.style; ME = m.me; NIK = m.nik; UID = m.userId; MORE = m.more || 0; AUTOHIDE = m.autoHide || 0; MANUAL = !!m.manual; OTHERS = m.others || []; PENDING = m.pending || null; CTX = m.ctx || CTX; render(prev); });
  // Tiers / leaders / VIPs changed (1.5.0): the header chip follows.
  app.on('context', m => { CTX = m.ctx; if (N && root && window.tiers) { const c = window.tiers.classify(N, CTX); N.leader = c.leader || N.leader; shell(); } });
  app.on('more', m => { MORE = m.count; showMore(); });
  app.on('others', m => { OTHERS = m.items || []; if (N && root && root.firstElementChild && !isMax()) window.popupChat.drawOthers(root.firstElementChild, chatEnv); });
  // Maximise/restore and Light/Dark re-draw in place (the mail frame takes the new type size / colours).
  let wasMax = null;
  app.on('winstate', m => { if (N && root && !!m.max !== wasMax) shell(); });
  app.on('theme', () => { if (N && root && (view.html || isMax())) shell(); });
  window.addEventListener('resize', () => fitFooter());
  function showMore() { const r = document.querySelector('.more-row'); if (!r) return; r.classList.toggle('on', MORE > 0); r.querySelector('b').textContent = MORE; size(); }
  app.ready();

  // ── layout ────────────────────────────────────────────────────────────────
  // v5: the next message of the same conversation redraws the window; what the person was typing (and attached,
  // and where the keyboard was) stays until it is sent or Esc clears it.
  const threadOf = n => n ? (n.targetUrl || n.id) : null;
  let kept = null;
  function render(prev) {
    if (ah) { ah.stop(); ah = null; } // a new message restarts the countdown
    const same = prev && threadOf(prev) === threadOf(N);
    kept = same && root ? { ed: root.querySelector('.ed')?.innerHTML || '', replying: !!root.firstElementChild?.classList.contains('replying'),
      att: chipsOf(root), focus: !!document.activeElement?.matches?.('.ed,[data-reply]') } : null;
    if (!same) { fullDraft = ''; fullAtt = ''; }
    // A system notice is iPop's own even when it links elsewhere ("Your EPop history is in iPop Mail" → /mail).
    if (/^system\./i.test(N.eventType || '')) N.module = 'system';
    const mod = MOD[N.module] || MOD.system;
    document.body.className = (STYLE === 'stack' ? 'card' : 'win') + ' m-' + (MOD[N.module] ? N.module : 'system') + (N.module === 'tickets' ? ' idesk' : '')
      + ' t-' + (N.tier || 'msg') + (N.kind === 'approval' ? ' k-approval' : '');
    root = document.getElementById('root');
    root.style.removeProperty('--m'); // module colour comes from body.m-* (popup.css), light and dark
    // body = normal view; more = "Read full message" link when cut (maximises). src = what the maximised layout
    // shows (popup-full.js; none = the info card); extras = more of it, fetched only once maximised.
    // A mail is titled with its sender; the popup's heading is the subject (Hide content: nothing of it).
    const subject = N.module === 'mail' && !N.hideContent ? app.mailSubject(N.body, N.tags) : '';
    const text = subject ? app.mailPreview(N.body, N.tags) : N.module === 'chat' ? app.plainChat(N.body) : N.body;
    view = { tools: [], chips: [], title: subject || N.title, who: null, body: `<p class="txt sel">${esc(text)}</p>`, more: true, done: 'Done', files: null,
      src: null, extras: null, fa: {}, sentLocal: [] };
    drawn = false; loaded = false; rang = false; extrasRun = false;
    shell();
    load().catch(() => { }).finally(() => {
      loaded = true;
      // A chat read somewhere else before the card loaded has nothing left to show.
      if (view.dismiss && !MANUAL) return closeOut('read');
      shell();
    });
  }

  // iDesk notifications carry the iDesk mark (and its blue) so they never read as iPop's own.
  const modIcon = () => N.module === 'tickets' ? '<img class="idesk-mark" src="idesk-mark.png" alt="iDesk">' : (ICON[N.module] || ICON.system);

  // From while the PC was off: which one this is, and that closing keeps it unread.
  const pendingStrip = () => PENDING
    ? `<div class="pending">${IC('history')}<b>${PENDING.index} of ${PENDING.total} pending</b><span>· arrived while this PC was off · closing keeps it unread</span></div>`
    : '';

  // 1.5.0 priority: approvals get the orange "Waiting for you" strip (mockup priority.html screen 3).
  const waitStrip = () => N.kind === 'approval' ? `<div class="prio-strip">${IC('alarm-clock')}<b>Waiting for you</b><span>· your approval is needed</span></div>` : '';
  // Header chip: "Approval", else "Your leader" (or "VIP") when a leader / VIP caused it.
  const tierChip = () => app.tagChips(N.tags) + (N.kind === 'approval' ? `<span class="chip appr hc">${IC('stamp')}Approval</span>`
    : N.leader ? `<span class="chip lead hc" title="${esc(N.leader)}">${IC('crown')}${N.leader === 'VIP' ? 'VIP' : 'Your leader'}</span>` : '');

  // Chat (BIGIS #162): "5 unread" next to the Chat label, the "+N other chats" host under the buttons, the auto-hide countdown.
  const unreadChip = () => N.module === 'chat' && view.unread ? `<span class="chip unr hc">${view.unread} unread</span>` : '';
  const chatHost = () => N.module === 'chat' ? '<div class="oth" data-oth></div>' : '';
  const chatEnv = { api, post, snack, openIPop: path => post({ type: 'openIPop', path: path || '/notifications' }), getOthers: () => OTHERS };
  function armChat(box) {
    const C = window.popupChat;
    C.wireOthers(box, chatEnv); C.drawOthers(box, chatEnv);
    if (!AUTOHIDE || MANUAL || !loaded || N.eventType === 'chat.emergency') return;
    if (!ah) {
      ah = C.autoHide({ ms: AUTOHIDE, onExpire: () => closeOut(), onTick: (l, held) => { if (ah) C.drawBar(root.firstElementChild, AUTOHIDE, l, held ? ah.holds() : []); } });
      if (document.hidden) ah.hold('hidden');
      // A minimised / hidden window (held while Busy) never counts down.
      if (!hiddenWired) { hiddenWired = true; document.addEventListener('visibilitychange', () => { if (ah) { if (document.hidden) ah.hold('hidden'); else ah.release('hidden', true); } }); }
    }
    C.bindAutoHide(ah, box, AUTOHIDE);
  }
  // Replying holds the countdown (and tells the app, which then keeps this card when another chat arrives).
  const startReply = () => { if (ah) ah.hold('reply'); post({ type: 'replying', on: true }); };
  const stopReply = box => { box.classList.remove('replying'); if (ah) ah.release('reply', true); post({ type: 'replying', on: false }); size(); };

  function shell() {
    const mod = MOD[N.module] || MOD.system;
    const time = timeShort(N.at);
    const max = STYLE !== 'stack' && isMax();
    wasMax = max;
    clearInterval(cdTimer);
    if (max) { if (ah) ah.stop(); ah = null; AUTOHIDE = 0; return shellFull(mod); } // reading it in full: no auto-hide any more
    const label = t => STYLE === 'stack' ? t.label.replace('Open in iPop ', 'Open ').replace('Open in iDesk ', 'iDesk ') : t.label;
    const sub = view.who && view.who.sub;
    const who = view.who ? `<div class="who"><span class="av" style="background:${avatarColor(view.who.name)}" ${view.who.photo ? `data-photo="${esc(view.who.photo)}"` : ''}>${esc(initials(view.who.name))}</span><span class="nm"><b>${esc(view.who.name)}</b><small>${esc(sub || '')}</small></span></div>` : '';
    const chips = view.chips.length ? `<div class="chips">${view.chips.map(c => `<span class="chip ${c.st ? 'st' : ''}">${esc(c.t)}</span>`).join('')}</div>` : '';
    const reply = view.reply ? replyBox() : '';
    const done = `<div class="done"><span class="ck">${ICON.check}</span><span id="doneText">${esc(view.done)}</span></div>`;
    const wasReplying = root.firstElementChild?.classList.contains('replying') || !!kept?.replying;
    const draft = root.querySelector('.ed')?.innerHTML || kept?.ed;
    const att = chipsOf(root) || kept?.att || '';
    // Normal view: a long message is cut with "Read full message" (maximises into the full layout).
    const more = view.more ? `<a class="more-link" data-full role="button" tabindex="0" hidden>${IC('maximize-2')}${esc(view.more === true ? 'Read full message' : view.more)}</a>` : '';
    const card = `<div class="mcard sel"><div class="clip">${view.body}</div>${more}${view.extra || ''}</div>`;
    const filesHtml = view.files && view.files.length && window.files ? window.files.cards(view.files) : '';

    if (STYLE === 'stack') {
      const tools = view.tools.map((t, i) => `<button class="btn ${t.cls || ''}" data-t="${i}" ${t.disabled ? 'disabled' : ''}>${label(t)}</button>`);
      root.innerHTML = `<div class="pop" data-drag><i class="bar"></i>
        <div class="hd"><span class="ico">${modIcon()}</span><span class="src"><b>${esc(mod.n)}</b><small>${esc(time)}</small></span><div class="more-row"><span>+<b>0</b> more waiting</span></div>${tierChip()}${unreadChip()}<button class="x" data-close title="Close" aria-label="Close">${ICON.x}</button></div>
        ${pendingStrip()}${waitStrip()}<div class="bd" tabindex="0" role="region" aria-label="Message"><div class="ttl2">${esc(view.title)}</div>${view.who ? `<div class="from">${who}</div>` : ''}${chips}<div class="msg sel">${view.body}${view.extra || ''}</div>${filesHtml}</div>
        ${reply}
        ${view.tools.length ? `<div class="acts">${tools.join('')}</div>` : ''}
        ${chatHost()}${done}</div>`;
    } else {
      root.innerHTML = `<div class="win">
        ${header(mod, time)}
        ${pendingStrip()}${waitStrip()}
        <div class="body"><div class="col"><h3 class="ptitle sel">${esc(view.title)}</h3>${failStrip()}${who}${chips}${card}${filesHtml}</div></div>
        ${reply}
        ${footer(view.tools)}
        ${chatHost()}${done}</div>`;
    }
    const box = root.firstElementChild;
    if (drawn) box.classList.add('again'); // re-draw (loaded, maximised, theme): no second entrance animation
    drawn = true;
    // Needs action: the icon rings once, when the content is in (a later re-draw doesn't ring again).
    if (loaded && !rang) { rang = true; if (N.tier === 'act') box.classList.add('ringing'); }
    if (wasReplying && view.reply) {
      box.classList.add('replying'); const ed = box.querySelector('.ed'); if (ed && draft) ed.innerHTML = draft;
      const q = box.querySelector('.att'); if (q && att) q.innerHTML = att;
      if (ed && kept?.focus) setTimeout(() => ed.focus(), 0);
      if (loaded) kept = null;
    }
    wire(box);
    if (filesHtml) window.files.wire(box, view.files);
    hydrate(box);
    if (STYLE === 'stack') showMore();
    if (N.module === 'chat') armChat(box);
    size();
    fitFooter();
    clipCheck();
  }

  // ── maximised: the full layout per source (1.5.1, mockup priority.html screen 7) ──
  let cdTimer = 0, extrasRun = false, fullDraft = '', fullAtt = '';
  // Uploaded attachment chips (they carry the upload id), to put back after a redraw.
  const chipsOf = el => el ? [...el.querySelectorAll('.attq span[data-id], .rte .att span[data-id]')].map(x => x.outerHTML).join('') : '';
  function shellFull(mod) {
    const F = window.popupFull;
    const appr = N.kind === 'approval';
    if (appr) document.body.classList.add('k-approval');
    const name = N.kind === 'approval' ? 'Approval' : /^meeting\./.test(N.eventType || '') ? 'Meeting' : mod.n;
    const env = { N, view, me: ME, nik: NIK, uid: UID, files: window.files, loaded };
    const draft = fullDraft;
    // Theme / Text size / details loaded redraw the window: uploaded attachments and the keyboard stay.
    fullAtt = chipsOf(root) || fullAtt || kept?.att || '';
    const focused = !!document.activeElement?.matches?.('[data-reply]') || !!kept?.focus;
    root.innerHTML = `<div class="win full">
      <div class="ttl" data-drag><span class="ic">${appr ? IC('stamp') : modIcon()}</span><b>${esc(name)}</b><small>· ${esc(F.when(N.at))}</small>${F.tierChip(N)}<span class="sp"></span>`
      + `<button class="wc" data-min title="Minimize">${ICON.min}</button><button class="wc" data-max title="Restore"></button><button class="wc x" data-close title="Close">${ICON.x}</button></div>
      ${pendingStrip()}${F.render(env)}
      <div class="done"><span class="ck">${ICON.check}</span><span id="doneText">${esc(view.done)}</span></div></div>`;
    const box = root.firstElementChild;
    if (drawn) box.classList.add('again');
    drawn = true;
    if (loaded && !rang) { rang = true; if (N.tier === 'act') box.classList.add('ringing'); }
    wireFull(box);
    const inp = box.querySelector('[data-reply]');
    if (draft && inp) { inp.value = draft; inp.dispatchEvent(new Event('input')); }
    const q = box.querySelector('.attq'); if (q && fullAtt) q.innerHTML = fullAtt;
    if (inp && focused) setTimeout(() => inp.focus(), 0);
    if (loaded) kept = null;
    hydrate(box);
    if (loaded && !extrasRun && view.extras) runExtras().then(changed => { if (changed && isMax()) shell(); });
  }

  // More of the source, only for the full layout (department, longer history, comments, checklist, cover).
  async function runExtras() {
    if (extrasRun || !view.extras) return false;
    extrasRun = true;
    try { await view.extras(); return true; } catch { return false; }
  }

  // A department for someone iPop only names (no NIK, no position — office rule): the VIP picker's people search,
  // matched by id so a namesake never lends their department.
  async function departmentOf(userId, name) {
    if (!userId || !name || name.length < 2) return null;
    const r = await api('GET', `api/notifier/people?q=${encodeURIComponent(name.trim().slice(0, 24))}`);
    const p = r.ok && (r.json || []).find(x => String(x.id).toLowerCase() === String(userId).toLowerCase());
    return (p && p.department) || null;
  }

  function wireFull(box) {
    const list = () => view.fullFiles || view.files || [];
    box.addEventListener('click', async e => {
      const t = e.target;
      const fp = t.closest('[data-fp]'); if (fp) { e.stopPropagation(); return window.files.preview(list(), +fp.dataset.fp); }
      const fd = t.closest('[data-fd]'); if (fd) { e.stopPropagation(); return window.files.download(list()[+fd.dataset.fd], fd, { labeled: true }); }
      if (t.closest('[data-dlall]')) return list().forEach((f, i) => setTimeout(() => window.files.download(f, box.querySelector(`[data-fd="${i}"]`), { labeled: true, quiet: i > 0 }), i * 160));
      const b = t.closest('button,[data-img],[data-more-rcpt],[data-sub]'); if (!b) return;
      if (b.hasAttribute('data-close')) return closeOut();
      if (b.hasAttribute('data-min')) return post({ type: 'minimize' });
      if (b.hasAttribute('data-max')) return;
      if (b.hasAttribute('data-img')) return viewer(b.src);
      if (b.hasAttribute('data-attach')) return box.querySelector('[data-file]').click();
      if (b.hasAttribute('data-more-rcpt')) { b.insertAdjacentHTML('beforebegin', view.src?.hidden?.[b.dataset.moreRcpt] || ''); b.remove(); return; }
      if (b.hasAttribute('data-quick')) { const i = box.querySelector('[data-reply]'); i.value = b.dataset.quick; i.dispatchEvent(new Event('input')); i.focus(); return; }
      if (b.hasAttribute('data-fsend')) return sendFull(box);
      if (b.dataset.r && b.closest('[data-rsvpseg]')) return rsvpFull(box, b);
      if (b.hasAttribute('data-sub')) return toggleSub(box, b);
      if (b.dataset.fa) {
        const fn = FULL_ACTIONS[b.dataset.fa]; if (!fn) return;
        if (b.disabled) return;
        b.disabled = true;
        try { await fn(b, box); } finally { if (document.body.contains(b)) b.disabled = false; }
      }
    });
    const inp = box.querySelector('[data-reply]'), sendBtn = box.querySelector('[data-fsend]');
    if (inp) {
      // A typed quick reply counts as replying: the window is not closed or taken over under the person's hands.
      inp.addEventListener('input', () => { sendBtn.disabled = !inp.value.trim(); fullDraft = inp.value; post({ type: 'replying', on: !!inp.value.trim() }); });
      // The quick reply is one line: Enter sends (mail too). Formatting and long replies: open it in iPop.
      inp.addEventListener('keydown', e => { if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); sendFull(box); } if (e.key === 'Escape' && inp.value) { e.stopPropagation(); inp.value = ''; fullDraft = ''; sendBtn.disabled = true; post({ type: 'replying', on: false }); } });
      inp.addEventListener('focus', () => post({ type: 'focus' }));
    }
    const file = box.querySelector('[data-file]');
    if (file) file.addEventListener('change', () => attach(box, file));
    window.files.thumbs(box);
    const seg = box.querySelector('[data-rsvpseg]'); if (seg) requestAnimationFrame(() => placeSeg(seg, true));
    // Meeting within the hour: live countdown.
    const cd = box.querySelector('[data-cd]');
    if (cd) cdTimer = setInterval(() => { if (!document.body.contains(cd)) return clearInterval(cdTimer); cd.textContent = window.popupFull.fmtCd(cd.dataset.cd); }, 1000);
    // Chat reads bottom-up: start at the newest message.
    if (view.src?.kind === 'chat') requestAnimationFrame(() => { const fb = box.querySelector('.fbody'); if (fb) fb.scrollTop = fb.scrollHeight; });
    document.body.dataset.esc = 'on';
  }

  function placeSeg(c, instant) {
    const th = c.querySelector(':scope>.thumb'), b = c.querySelector(':scope>button.on');
    if (!th) return;
    if (!b) { th.style.opacity = '0'; return; }
    th.style.opacity = '1';
    if (instant || window.reducedMotion()) th.style.transition = 'none';
    th.style.width = b.offsetWidth + 'px'; th.style.height = b.offsetHeight + 'px'; th.style.transform = `translate(${b.offsetLeft}px,${b.offsetTop}px)`;
    if (instant || window.reducedMotion()) { void th.offsetWidth; th.style.transition = ''; }
  }

  const okSnack = text => window.files.snack(`${window.files.CHECK}<span>${esc(text)}</span>`);
  const failSnack = text => window.files.snack(`${IC('circle-alert')}<span>${esc(text)}</span>`);

  // Quick reply in the full layout: the loader's own send path; the message joins the conversation, the window stays.
  async function sendFull(box) {
    const inp = box.querySelector('[data-reply]'), btn = box.querySelector('[data-fsend]');
    const text = inp && inp.value.trim();
    if (!text || !view.send || btn.classList.contains('busy')) return;
    btn.classList.add('busy'); btn.disabled = true; inp.disabled = true;
    const ids = [...box.querySelectorAll('.attq span[data-id]')].map(s => s.dataset.id);
    const html = '<p>' + esc(text).replace(/\n/g, '<br/>') + '</p>';
    let fail;
    try { fail = await (view.reply?.rich ? view.send(html, ids) : view.send(text)); }
    catch { fail = "Couldn't send the reply. Try again."; }
    btn.classList.remove('busy'); inp.disabled = false;
    if (fail) { btn.disabled = false; failSnack(fail); inp.focus(); return; }
    inp.value = ''; fullDraft = ''; fullAtt = ''; btn.disabled = true;
    post({ type: 'replying', on: false });
    box.querySelectorAll('.attq span').forEach(s => s.remove());
    const convo = box.querySelector('[data-convo]');
    if (convo) {
      convo.querySelector('.sysline.empty')?.remove();
      convo.insertAdjacentHTML('beforeend', window.popupFull.bubbles([{ me: true, text, at: new Date().toISOString(), status: 'Sent' }], ME).replace(/^<div class="daysep">[^<]*<\/div>/, '').replace('class="cm me"', 'class="cm me in"'));
      const fb = box.querySelector('.fbody'); fb.scrollTo({ top: fb.scrollHeight, behavior: window.reducedMotion() ? 'auto' : 'smooth' });
    }
    okSnack(view.done || 'Sent');
    inp.focus();
  }

  // Reply / Reply all hint under the reply box (mail).
  function updateReplyHint() {
    const el = document.getElementById('replyTo'); if (!el) return;
    if (!view.mail) return;
    const p = window.popupLoaders.replyPlan(view.mail, view.replyAll, { nik: NIK, userId: UID });
    el.textContent = (view.replyAll ? 'Reply all' : 'Reply') + (p.notice ? ' · ' + p.notice : ` · to ${p.to.length + p.cc.length} ${p.to.length + p.cc.length === 1 ? 'person' : 'people'}`);
  }

  async function rsvpFull(box, b) {
    const mt = view.src?.mt; if (!mt) return;
    const seg = b.closest('[data-rsvpseg]'), was = seg.querySelector(':scope>button.on');
    seg.querySelectorAll(':scope>button').forEach(x => x.classList.toggle('on', x === b)); placeSeg(seg);
    const r = await api('POST', `api/meetings/${mt.id}/rsvp`, { response: b.dataset.r });
    if (!r.ok) {
      seg.querySelectorAll(':scope>button').forEach(x => x.classList.toggle('on', x === was)); placeSeg(seg);
      return failSnack(r.json?.message || "Couldn't send your answer. Try again.");
    }
    mt.myResponse = b.dataset.r;
    const my = box.querySelector('[data-myrsvp]');
    if (my) { my.className = 'rsvp tick ' + ({ accept: 'y', maybe: 'm', decline: 'n' })[b.dataset.r]; my.textContent = ({ accept: 'Going', maybe: 'Maybe', decline: 'Declined' })[b.dataset.r]; }
    await markRead();
    okSnack(({ accept: `Accepted — ${mt.organizerName || 'the organiser'} will see you are going`, maybe: 'Marked as maybe', decline: 'Declined' })[b.dataset.r]);
  }

  // Checklist = the task's subtasks; ticking one moves it (same route as Mark as done).
  async function toggleSub(box, li) {
    if (li.classList.contains('busy')) return;
    const on = !li.classList.contains('ok');
    li.classList.add('busy'); li.classList.toggle('ok', on); li.querySelector('.chk').classList.toggle('on', on); li.setAttribute('aria-checked', String(on)); progress(box);
    const res = await api('POST', `api/projects/tasks/${li.dataset.sub}/move`, { status: on ? 'done' : (li.dataset.was || 'todo') });
    li.classList.remove('busy');
    if (!res.ok) { li.classList.toggle('ok', !on); li.querySelector('.chk').classList.toggle('on', !on); li.setAttribute('aria-checked', String(!on)); progress(box); failSnack(res.json?.message || "Couldn't update the checklist."); }
  }
  function progress(box) {
    const all = box.querySelectorAll('.checklist li').length, d = box.querySelectorAll('.checklist li.ok').length;
    const bar = box.querySelector('[data-pbar]'), txt = box.querySelector('[data-ptxt]');
    if (bar && all) bar.style.setProperty('--w', Math.round(d / all * 100) + '%');
    if (txt && all) txt.textContent = `${d} of ${all}`;
  }

  const openTarget = url => /^https?:\/\//i.test(url || '') ? post({ type: 'openUrl', url }) : openIPop(url);
  // Buttons of the full layouts (data-fa). Loaders may override one with view.fa[key].
  const FULL_ACTIONS = new Proxy({
    read: async b => saveRead(b, markRead),
    approve: async b => decide(b, 'approve'),
    reject: async b => confirmReject(b),
    open: async () => { openTarget(N.targetUrl); await markRead(); closeOut('open'); },
    snooze: async b => snoozeMenu(b, N.module === 'calendar'),
    replyall: async b => {
      view.replyAll = !view.replyAll; b.classList.toggle('on', view.replyAll); b.setAttribute('aria-pressed', String(view.replyAll));
      const i = b.closest('.factions').querySelector('[data-reply]'); if (i) { i.placeholder = view.replyAll ? 'Reply all…' : `Reply to ${firstName(view.mail?.senderName) || 'the sender'}…`; i.focus(); }
    },
  }, { get: (base, k) => (view.fa && view.fa[k]) || base[k] });

  // ── shared header + footer (every module; 1.4.0 mockup docs/mockups/notifier/aligned.html §1) ──
  // Header: neutral, module colour only in the 28 px icon chip. – □ ✕ identical in every window.
  function header(mod, time) {
    const name = /^meeting\./.test(N.eventType || '') ? 'Meeting' : mod.n;
    return `<div class="ttl" data-drag><span class="ic">${modIcon()}</span><b>${esc(name)}</b><small>· ${esc(time)}</small>${tierChip()}${unreadChip()}<span class="sp"></span>`
      + `<button class="wc" data-min title="Minimize">${ICON.min}</button><button class="wc" data-max title="Maximize"></button><button class="wc x" data-close title="Close">${ICON.x}</button></div>`;
  }

  // Footer: row 1 = the main action, full width, in the module colour; row 2 = up to 3 equal buttons. More than
  // 4 actions: row 2 keeps 2 and the rest go under "More" (tools marked `more` go there first).
  // Maximised: one row inside the reading column (main action twice as wide).
  function footer(tools) {
    if (!tools.length) return '';
    const plan = footerPlan(tools);
    const btn = i => { const t = tools[i]; return `<button class="tb2 ${i === plan.primary ? 'p' : ''} ${t.cls === 'r' ? 'r' : ''}" data-t="${i}" ${t.disabled ? 'disabled' : ''}>${t.label}</button>`; };
    const moreBtn = plan.menu.length ? `<button class="tb2" data-more>${IC('ellipsis')}More</button>` : '';
    const row2 = plan.row2.map(btn).join('') + moreBtn;
    return `<div class="tools"><div class="inner">${plan.primary >= 0 ? btn(plan.primary) : ''}${row2 ? `<div class="r2">${row2}</div>` : ''}</div></div>`;
  }

  // Which tool is the main button, which sit in row 2 and which go under "More" (tests/notifier-popup-footer.test.cjs).
  function footerPlan(tools) {
    if (!tools.length) return { primary: -1, row2: [], menu: [] };
    let primary = tools.findIndex(t => /(^|\s)p(\s|$)/.test(t.cls || ''));
    if (primary < 0) primary = 0;
    const rest = tools.map((_, i) => i).filter(i => i !== primary);
    if (rest.length <= 3) return { primary, row2: rest, menu: [] };
    const keep = [...rest.filter(i => !tools[i].more), ...rest.filter(i => tools[i].more)].slice(0, 2);
    return { primary, row2: rest.filter(i => keep.includes(i)), menu: rest.filter(i => !keep.includes(i)) };
  }
  window.__notifierFooterPlan = footerPlan;

  // Row 2 doesn't fit (Large text, long labels): drop the icons, keep the words.
  function fitFooter() {
    const r2 = root && root.querySelector('.win .r2'); if (!r2) return;
    r2.classList.remove('tight');
    requestAnimationFrame(() => {
      if ([...r2.children].some(b => b.scrollWidth > b.clientWidth + 1)) r2.classList.add('tight');
    });
  }

  // Normal view: a long message is cut (with a fade) and "Read full message" maximises the window.
  function clipCheck() {
    requestAnimationFrame(() => {
      const clip = root && root.querySelector('.win .clip'), link = root && root.querySelector('.win [data-full]');
      if (!clip || !link) return;
      const cut = clip.scrollHeight > clip.clientHeight + 4;
      clip.classList.toggle('cut', cut);
      link.hidden = !cut;
    });
  }

  function moreMenu(btn) {
    document.querySelectorAll('.menu').forEach(m => m.remove());
    const plan = footerPlan(view.tools);
    const m = document.createElement('div'); m.className = 'menu';
    m.innerHTML = plan.menu.map(i => `<button data-t="${i}">${view.tools[i].label}</button>`).join('');
    document.body.appendChild(m);
    const r = btn.getBoundingClientRect();
    m.style.left = Math.max(10, Math.min(window.innerWidth - m.offsetWidth - 10, r.right - m.offsetWidth)) + 'px';
    m.style.top = Math.max(10, r.top - m.offsetHeight - 6) + 'px';
    m.onclick = e => { const b = e.target.closest('[data-t]'); m.remove(); if (b) runTool(root.firstElementChild, +b.dataset.t, btn); };
    setTimeout(() => document.addEventListener('click', () => m.remove(), { once: true }), 0);
  }

  function replyBox() {
    const r = view.reply;
    const rich = r.rich ? `<div class="rt"><button data-cmd="bold" title="Bold">B</button><button data-cmd="italic" title="Italic"><i>I</i></button><button data-cmd="underline" title="Underline"><u>U</u></button><button data-cmd="insertUnorderedList" title="List">•</button>${r.attach ? '<button data-attach title="Attach">' + IC('paperclip') + '</button>' : ''}</div>` : '';
    return `<div class="reply"><div class="rte">${rich}<div class="ed" contenteditable="true" data-ph="${esc(r.placeholder || 'Write a reply…')}"></div><div class="att"></div>
      <div class="err" hidden></div><div class="rf"><small id="replyTo">${esc(r.hint || '')}</small><button class="${STYLE === 'stack' ? 'btn' : 'tb2'}" data-cancel>Cancel</button><button class="${STYLE === 'stack' ? 'btn' : 'tb2'} p" data-send>${IC('send')}Send</button></div></div>
      <input type="file" hidden multiple data-file></div>`;
  }

  function wire(box) {
    box.addEventListener('click', async e => {
      const b = e.target.closest('button,[data-img],[data-nas],.more-link'); if (!b) return;
      if (b.hasAttribute('data-close')) return closeOut();
      if (b.hasAttribute('data-min')) return post({ type: 'minimize' });
      if (b.hasAttribute('data-max')) return; // bridge.js toggles maximise
      if (b.hasAttribute('data-more')) { e.stopPropagation(); return moreMenu(b); }
      if (b.hasAttribute('data-full')) return post({ type: 'readFull' });
      if (b.hasAttribute('data-retry')) { b.disabled = true; b.innerHTML = IC('loader-circle', 'spin') + 'Loading…'; return render(N); }
      if (b.hasAttribute('data-cancel')) return stopReply(box);
      if (b.hasAttribute('data-send')) return send(box, b);
      if (b.hasAttribute('data-cmd')) { e.preventDefault(); document.execCommand(b.dataset.cmd); return; }
      if (b.hasAttribute('data-attach')) return box.querySelector('[data-file]').click();
      if (b.hasAttribute('data-img')) return viewer(b.src);
      if (b.hasAttribute('data-nas')) return nasMenu(b, b.dataset.nas, b.dataset.path);
      if (b.classList.contains('more-link')) return post({ type: 'readFull' });
      if (b.dataset.t != null) return runTool(box, +b.dataset.t, b);
    });
    const file = box.querySelector('[data-file]');
    if (file) file.addEventListener('change', () => attach(box, file));
    box.querySelectorAll('.ed').forEach(ed => ed.addEventListener('keydown', e => {
      // Mail (rich) sends with Ctrl+Enter; chat and iDesk replies send on Enter like the chat itself (Shift+Enter = new line).
      const plainSend = !view.reply?.rich && !e.shiftKey && !e.isComposing;
      if (e.key === 'Enter' && (e.ctrlKey || e.metaKey || plainSend)) { e.preventDefault(); send(box, box.querySelector('[data-send]')); }
      if (e.key === 'Escape') { e.stopPropagation(); stopReply(box); }
    }));
    document.body.dataset.esc = 'on';
    if (STYLE === 'stack') { box.addEventListener('mouseenter', size); box.addEventListener('mouseleave', size); }
  }

  async function runTool(box, i, b) {
    const t = view.tools[i];
    if (!t) return;
    if (t.reply) { view.replyAll = !!t.all; box.classList.add('replying'); startReply(); updateReplyHint(); size(); setTimeout(() => box.querySelector('.ed')?.focus(), 30); post({ type: 'focus' }); return; }
    if (b) b.disabled = true;
    try { await t.run(b); } finally { if (b && document.body.contains(b)) b.disabled = false; }
  }

  // Images, avatars and the mail iframe are filled in after the HTML is on screen.
  function hydrate(box) {
    box.querySelectorAll('[data-photo]').forEach(async el => {
      const url = await image('api/photos/' + el.dataset.photo);
      if (url) { el.style.backgroundImage = `url("${url}")`; el.textContent = ''; }
    });
    box.querySelectorAll('img[data-src]').forEach(async img => {
      const url = await image(img.dataset.src);
      if (url) { img.src = url; img.onload = size; } else img.remove();
    });
    box.querySelectorAll('iframe[data-mail]').forEach(frame => { if (view.html) mailFrame(frame, view.html, { max: isMax() && STYLE !== 'stack', onFit: size }); });
  }

  // v1 stacked card only: its height follows the content (the window style has one fixed size).
  function size() {
    if (STYLE !== 'stack') { clipCheck(); return; }
    requestAnimationFrame(() => {
      const box = root.firstElementChild; if (!box) return;
      let h = 0;
      for (const el of box.children) {
        if (getComputedStyle(el).display === 'none' || el.classList.contains('bar')) continue;
        // The scroll area asks for its full content; .bd (v1 card) asks for what its capped message shows.
        if (el.classList.contains('more-row')) continue;
        const scroll = el.classList.contains('body');
        h += scroll ? Math.min(el.scrollHeight, 2000) : el.classList.contains('bd') ? el.scrollHeight : el.offsetHeight;
      }
      post({ type: 'size', height: Math.ceil(h) + 2 });
    });
  }

  // until (ISO, snooze only): when the app brings it back.
  function closeOut(action, until) {
    const box = root.firstElementChild;
    box.classList.add('out');
    setTimeout(() => post(action ? { type: 'done', action, until: until || null } : { type: 'close' }), 260);
  }

  function finish(text, action, until) {
    const box = root.firstElementChild;
    document.getElementById('doneText').textContent = text;
    box.classList.remove('replying'); box.classList.add('sent');
    size();
    setTimeout(() => closeOut(action || 'done', until), 1400);
  }

  // Snooze menu (1.5.0, mockup screen 3): the server hides it until then, the app brings it back.
  function snoozeTimes(withFive) {
    const now = new Date(), t = new Date(now); t.setDate(t.getDate() + 1); t.setHours(8, 0, 0, 0);
    const hm = d => d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
    return [
      ...(withFive ? [{ label: 'In 5 minutes', icon: 'clock-2', at: new Date(+now + 5 * 60000), say: () => 'Snoozed for 5 minutes' }] : []),
      { label: 'In 15 minutes', icon: 'clock-3', at: new Date(+now + 15 * 60000) },
      { label: 'In 1 hour', icon: 'clock', at: new Date(+now + 3600000), hour: true },
      { label: 'Tomorrow 08:00', icon: 'sunrise', at: t, day: true },
    ].map(x => Object.assign(x, { text: x.say ? x.say() : 'Snoozed until ' + (x.day ? 'tomorrow 08:00' : hm(x.at)) }));
  }
  function snoozeMenu(btn, withFive) {
    document.querySelectorAll('.menu').forEach(m => m.remove());
    // A chat popup: Snooze mutes its room (popup-chat.js snoozeChat), 1 hour only.
    const n = N, room = n.module === 'chat' ? window.popupChat.roomOfUrl(n.targetUrl) : null;
    const opts = snoozeTimes(withFive).filter(o => !room || o.hour);
    // A chat card doesn't close itself while the person is choosing (the menu sits outside the card: no hover there).
    const held = ah, free = () => held?.release('menu', true);
    if (held) held.hold('menu');
    const m = document.createElement('div'); m.className = 'menu snz';
    m.innerHTML = `<div class="mh">Snooze until</div>` + opts.map((o, i) => `<button data-sn="${i}">${IC(o.icon)}${esc(o.label)}</button>`).join('');
    document.body.appendChild(m);
    const r = btn.getBoundingClientRect();
    m.style.left = Math.max(10, Math.min(window.innerWidth - m.offsetWidth - 10, r.right - m.offsetWidth)) + 'px';
    m.style.top = Math.max(10, r.top - m.offsetHeight - 6) + 'px';
    m.onclick = async e => {
      const b = e.target.closest('[data-sn]'); if (!b) return;
      e.stopPropagation(); m.remove();
      const o = opts[+b.dataset.sn];
      const until = o.at.toISOString();
      const res = room ? null : await onRow('snooze', { until });
      if (res && isGone(res)) return finishGone();
      const done = room ? await window.popupChat.snoozeChat(api, n, room, until) : res.ok && o;
      if (done) finish(done.text, done.again === false ? 'done' : 'snooze', until); else { free(); snack("Couldn't snooze. Try again."); }
    };
    setTimeout(() => document.addEventListener('click', () => { if (m.isConnected) { m.remove(); free(); } }, { once: true }), 0);
  }
  const snoozeTool = withFive => ({ label: IC('alarm-clock') + 'Snooze', run: async b => snoozeMenu(b, withFive) });

  const openIPop = path => post({ type: 'openIPop', path: path || '/notifications' });
  // Snooze / read of this notification (a live chat card has a made-up id: popup-chat.js rowId finds the real one).
  const onRow = async (action, body) => {
    const id = await window.popupChat.rowId(api, N);
    // No row found for a made-up id is not "deleted": it may not be written yet, or iPop wasn't reachable.
    return id ? api('POST', `api/notifications/v1/notifications/${id}/${action}`, body) : { ok: false, status: 0 };
  };
  // 404 = deleted elsewhere: trying again can never work, so say so and close.
  const isGone = r => !!r && r.status === 404;
  const finishGone = () => finish('This notification no longer exists', 'gone');
  const markRead = () => onRow('read');
  // Footer (1.4.0): the tool with cls 'p' is row 1; the others are row 2 (≤3, else "More" — `more: true` goes there
  // first); cls 'r' = soft red. "Open in iPop" as the main action, "Open" in row 2. Always "Mark as read" in full.
  const openTool = (label, path, primary) => ({ label: IC('arrow-up-right') + label, cls: primary ? 'p' : '', run: async () => { openIPop(path || N.targetUrl); await markRead(); closeOut('open'); } });
  const readTool = { label: IC('check') + 'Mark as read', run: async b => saveRead(b, markRead) };
  const id = re => (N.targetUrl || '').match(re)?.[1];

  // ── v5: detail failed, Mark as read that waits, Approve / Reject ─────────
  const failStrip = () => loaded && view.detailFailed
    ? `<div class="dfail" role="status">${IC('cloud-off')}<span>Showing the short version. The full message couldn't load.</span><button type="button" data-retry>${IC('rotate-cw')}Retry</button></div>` : '';

  // What a "Mark as read" came to (tests/notifier-popup-gone.test.cjs).
  function readOutcome(res) {
    const failed = res.filter(r => !(r && r.ok));
    if (!failed.length) return 'read';
    if (failed.every(isGone)) return 'gone';
    return failed.some(r => !r || !r.status || r.status >= 500) ? 'offline' : 'failed';
  }
  window.__notifierReadOutcome = readOutcome;

  // Mark as read closes the window only once iPop saved it; a failure keeps it open with the reason and Try again.
  async function saveRead(b, fn) {
    const box = root.firstElementChild; if (!box) return;
    box.querySelectorAll('.rerr').forEach(x => x.remove());
    const html = b ? b.innerHTML : '';
    if (b) b.innerHTML = IC('loader-circle', 'spin') + (b.classList.contains('ib2') ? '' : 'Saving…');
    let res = [];
    try { res = [].concat(await fn()); } catch { res = [null]; }
    const outcome = readOutcome(res);
    if (outcome === 'read') return closeOut('read');
    if (outcome === 'gone') return finishGone();
    if (b && document.body.contains(b)) b.innerHTML = html;
    const foot = box.querySelector('.tools, .factions, .acts'); if (!foot) return;
    const err = document.createElement('div'); err.className = 'rerr'; err.setAttribute('role', 'alert');
    err.innerHTML = `${IC('circle-alert')}<span>Couldn't mark it as read.${outcome === 'offline' ? " iPop isn't reachable right now." : ''}</span><button type="button">Try again</button>`;
    foot.before(err);
    err.querySelector('button').onclick = () => { err.remove(); saveRead(b && document.body.contains(b) ? b : null, fn); };
    size();
  }

  // Approvals: Approve / Reject right here only when iPop can decide this one (GET api/notifier/approvals/{id}
  // answers canDecide; News for now). Otherwise "Open to approve". Never Mark as read: it stays until decided or snoozed.
  async function approvalTools() {
    const r = await api('GET', `api/notifier/approvals/${N.id}`);
    view.canDecide = !!(r.ok && r.json && r.json.canDecide);
    const open = { ...openTool(view.canDecide ? 'Open' : 'Open to approve', null, !view.canDecide) };
    view.tools = view.canDecide
      ? [{ label: IC('check') + 'Approve', cls: 'p', run: b => decide(b, 'approve') }, { label: IC('x') + 'Reject', cls: 'r', run: b => confirmReject(b) }, open, snoozeTool(false)]
      : [open, snoozeTool(false)];
  }
  const requester = () => N.actorName || 'The requester';
  async function decide(b, how) {
    if (b) { b.disabled = true; b.innerHTML = IC('loader-circle', 'spin') + (how === 'approve' ? 'Approving…' : 'Rejecting…'); }
    const r = await api('POST', `api/notifier/approvals/${N.id}/decision`, { decision: how });
    if (!r.ok) {
      if (b && document.body.contains(b)) { b.disabled = false; b.innerHTML = how === 'approve' ? IC('check') + 'Approve' : IC('x') + 'Reject'; }
      return failSnack(r.json?.message || "Couldn't save your decision. Try again.");
    }
    await markRead();
    finish(`${how === 'approve' ? 'Approved' : 'Rejected'} · ${firstName(requester())} will be told`, how);
  }
  // Reject asks once — no reason field (owner decision). Focus starts on Cancel; Esc closes the question, not the window.
  function confirmReject(from) {
    return new Promise(res => {
      const scrim = document.createElement('div'); scrim.className = 'rjscrim';
      scrim.innerHTML = `<div class="rjdlg" role="alertdialog" aria-modal="true" aria-labelledby="rjh" aria-describedby="rjp">
        <h4 id="rjh">Reject this request?</h4><p id="rjp">${esc(requester())} will be told it wasn't approved.</p>
        <div class="acts2"><button class="tb2" data-x>Cancel</button><button class="tb2 dng" data-ok>${IC('x')}Reject</button></div></div>`;
      document.body.appendChild(scrim); window.icons();
      let untrap = () => { };
      const close = go => { untrap(); scrim.remove(); if (from && document.body.contains(from)) from.focus(); res(); if (go) decide(from, 'reject'); };
      untrap = kbd.trap(scrim, () => close(false));
      scrim.querySelector('[data-x]').onclick = () => close(false);
      scrim.onclick = e => { if (e.target === scrim) close(false); };
      scrim.querySelector('[data-ok]').onclick = () => close(true);
      scrim.querySelector('[data-x]').focus();
    });
  }

  // ── per module ────────────────────────────────────────────────────────────
  async function load() {
    // The 08:00 / 13:00 summary: not a notification of its own, so no snooze; "Mark as read" = the quiet rows it counts.
    if (N.eventType === 'system.digest') {
      view.more = false;
      view.tools = [{ label: IC('arrow-up-right') + 'Open inbox', cls: 'p', run: async () => { post({ type: 'openInbox' }); closeOut('open'); } },
        ...(N.digestIds?.length ? [{ label: IC('check') + 'Mark as read', run: async b => saveRead(b, () => api('POST', 'api/notifications/v1/notifications/bulk-read', { requestIds: N.digestIds })) }] : [])];
      return;
    }
    // Hide content: who or which app, nothing more, so no detail is read. A window the person opened shows it all.
    if (N.hideContent && !MANUAL) {
      const label = N.module === 'tickets' ? 'Open in iDesk' : N.module === 'chat' ? 'Open chat' : 'Open in iPop';
      view.more = false;
      view.tools = [openTool(label, null, true), ...(N.kind === 'approval' ? [] : [readTool]), ...(N.tier === 'act' ? [snoozeTool(false)] : [])];
      // A meeting can still be joined in one click: the meeting is read for how to join it, nothing of it is shown.
      if (N.module === 'calendar') {
        const to = await window.popupLoaders.meetingOf(api, N.targetUrl);
        if (to.key || to.link) view.tools = [{ label: IC('video') + 'Join now', cls: 'p', run: window.popupLoaders.joinNow({ ...to, openIPop, post, markRead, finish }) }, openTool('Open', null, false), ...view.tools.slice(1)];
      }
      return;
    }
    // A detail read that failed (not "not found / not yours") is said on screen with Retry instead of a silent short version.
    const v = view;
    const track = async (method, path, body) => {
      const r = await api(method, path, body);
      if (method === 'GET' && !r.ok && r.status !== 404 && r.status !== 403) v.detailFailed = true;
      return r;
    };
    const loaders = window.popupLoaders.make({ N, view, NIK, UID, ME, api: track, image, esc, post, snack, id, G, openIPop, markRead, openTool, readTool,
      snoozeTool, closeOut, finish, okSnack, failSnack, departmentOf, saveRead, manual: MANUAL });
    const fn = loaders[N.module];
    if (!(fn && await fn() !== false)) view.tools = [openTool('Open in iPop', null, true), readTool, ...(N.tier === 'act' ? [snoozeTool(false)] : [])];
    if (N.kind === 'approval') await approvalTools();
  }

  // ── reply ─────────────────────────────────────────────────────────────────
  async function send(box, btn) {
    if (!view.send) return;
    const ed = box.querySelector('.ed');
    const text = ed.innerText.trim();
    const err = box.querySelector('.err');
    if (!text) { ed.focus(); return; }
    btn.disabled = true; btn.textContent = 'Sending…'; err.hidden = true;
    const ids = [...box.querySelectorAll('.att span[data-id]')].map(s => s.dataset.id);
    // A thrown error (bug, lost bridge) must never leave the button stuck at "Sending…".
    let fail;
    try { fail = await (view.reply.rich ? view.send(clean(ed), ids) : view.send(text)); }
    catch { fail = "Couldn't send the reply. Try again."; }
    btn.disabled = false; btn.innerHTML = IC('send') + 'Send';
    if (fail) snack(fail);
    if (fail) { err.textContent = fail; err.hidden = false; size(); return; }
    finish(view.done, 'reply');
  }

  // Typed HTML only: bold/italic/underline/lists/line breaks. Pasted formatting and anything else is dropped.
  function clean(ed) {
    const ok = new Set(['B', 'STRONG', 'I', 'EM', 'U', 'UL', 'OL', 'LI', 'BR', 'P', 'DIV']);
    const walk = n => [...n.childNodes].map(c => {
      if (c.nodeType === 3) return esc(c.textContent);
      if (c.nodeType !== 1) return '';
      const inner = walk(c);
      if (!ok.has(c.tagName)) return inner;
      const tag = c.tagName === 'DIV' ? 'p' : c.tagName.toLowerCase();
      return tag === 'br' ? '<br/>' : `<${tag}>${inner}</${tag}>`;
    }).join('');
    const html = walk(ed).trim();
    return /^<(p|ul|ol)>/.test(html) ? html : `<p>${html}</p>`;
  }

  async function attach(box, input) {
    const list = box.querySelector('.attq') || box.querySelector('.att');
    for (const f of [...input.files].slice(0, 5)) {
      if (f.size > 25 * 1024 * 1024) { snack(`${f.name} is too large here — attach it in iPop.`); continue; }
      post({ type: 'replying', on: true }); // an attached file is a reply in the making
      const chip = document.createElement('span'); chip.innerHTML = IC('loader-circle', 'spin') + esc(f.name); list.appendChild(chip); size();
      const data = await new Promise(res => { const r = new FileReader(); r.onload = () => res(String(r.result).split(',')[1]); r.readAsDataURL(f); });
      const r = await new Promise(res => { const idn = Math.random(); const h = m => { if (m.ref === idn) res(m); }; app.on('uploadResult', h); post({ type: 'upload', ref: idn, name: f.name, mime: f.type || 'application/octet-stream', data }); });
      if (r.id) { chip.dataset.id = r.id; chip.innerHTML = IC('paperclip') + esc(f.name); }
      else { chip.remove(); snack(r.error || `Couldn't attach ${f.name}.`); }
    }
    input.value = '';
  }

})();
