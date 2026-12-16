// Notifier popup › per-module loaders (split out of popup.js, BIGIS 71): each fills `view` for one source — title,
// person, chips, body, files, reply, the footer tools and the full layout's data (view.src / view.extras / view.fa).
// make(ctx) is called once per notice; ctx carries the notice, the view and the shared actions of popup.js.
(function () {
    // Same rules as the web (IPop.Web/Services/MailAddressing.ForReply).
    function replyPlan(d, all, nik) {
      const me = (nik || '').toLowerCase(), isMe = n => (n || '').toLowerCase() === me;
      const seen = new Set([me]), to = [], cc = [];
      const of = t => (d.recipients || []).filter(r => r.recipientType === t && !isMe(r.nik));
      let notice = null;
      if (isMe(d.senderNik)) {
        const toP = of('to'), primary = toP.length ? toP : of('cc');
        primary.forEach(r => { if (!seen.has(r.nik.toLowerCase())) { seen.add(r.nik.toLowerCase()); to.push(r.nik); } });
        if (all && toP.length) of('cc').forEach(r => { if (!seen.has(r.nik.toLowerCase())) { seen.add(r.nik.toLowerCase()); cc.push(r.nik); } });
        return { to, cc, count: to.length + cc.length, notice: to.length ? null : 'This mail has no other recipients to reply to.' };
      }
      if (d.senderIsActive) { seen.add((d.senderNik || '').toLowerCase()); to.push(d.senderNik); }
      else notice = `${d.senderName} doesn't have an active iPop account, so a reply can't reach them. Reply in iPop and add who should get it.`;
      if (all && d.canReplyAll) {
        of('to').forEach(r => { if (!seen.has(r.nik.toLowerCase())) { seen.add(r.nik.toLowerCase()); to.push(r.nik); } });
        of('cc').forEach(r => { if (!seen.has(r.nik.toLowerCase())) { seen.add(r.nik.toLowerCase()); cc.push(r.nik); } });
      }
      return { to, cc, count: to.length + cc.length, notice };
    }
    function quoteOf(d) {
      const stamp = d.sentAt ? new Date(d.sentAt).toLocaleString([], { weekday: 'short', day: '2-digit', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit' }) : 'earlier';
      return `<details class="mail-quote"><summary class="mail-quote-toggle" title="Show quoted message">⋯</summary><div class="mail-quote-inner"><div class="mail-quote-attr">On ${esc(stamp)}, ${esc(d.senderName)} wrote:</div><blockquote>${d.body}</blockquote></div></details>`;
    }

  function make(c) {
    const { N, view, NIK, ME, api, image, esc, post, snack, id, G, openIPop, markRead, openTool, readTool, snoozeTool,
      closeOut, finish, okSnack, failSnack, departmentOf, saveRead } = c;
    const plan = (d, all) => replyPlan(d, all, NIK);

    async function mail() {
      const mid = id(new RegExp('mailId=' + G));
      if (!mid) return false;
      const r = await api('GET', `api/mail/${mid}`);
      if (!r.ok) return false;
      const d = r.json; view.mail = d;
      view.title = d.subject || '(no subject)';
      const to = (d.recipients || []).filter(x => x.recipientType === 'to').map(x => x.name);
      const cc = (d.recipients || []).filter(x => x.recipientType === 'cc').map(x => x.name);
      const more = Math.max(0, (d.recipientTotal || 0) - to.length - cc.length);
      view.who = { name: d.senderName, sub: 'to ' + [...to.slice(0, 3)].join('; ') + (to.length > 3 ? ` +${to.length - 3}` : '') + (cc.length ? ` · cc ${cc.slice(0, 2).join('; ')}${cc.length > 2 ? ` +${cc.length - 2}` : ''}` : '') + (more ? ` +${more}` : ''),
        subFull: 'to ' + to.join('; ') + (cc.length ? ` · cc ${cc.join('; ')}` : '') + (more ? ` +${more} more` : '') };
      if (d.importance === 'high') view.chips.push({ t: 'High importance', st: true });
      view.html = d.isHtml ? d.body : `<p style="white-space:pre-wrap">${esc(d.bodyText || d.body)}</p>`;
      if (d.signature) view.html += `<div style="margin-top:12px;color:#6e6e73">${d.signature}</div>`;
      const atts = (d.attachments || []);
      const pics = atts.filter(a => (a.mimeType || '').startsWith('image/'));
      const pic = a => `<img class="img" data-img data-src="api/mail/attachments/${a.id}/download?inline=true" alt="${esc(a.fileName)}">`;
      view.body = `<iframe data-mail sandbox="allow-same-origin" title="Message"></iframe>` + pics.slice(0, 2).map(pic).join('');
      // 1.5.0: every attachment is a file card with Preview + Download (pictures also show inline above).
      view.files = atts.map(a => ({ name: a.fileName, path: `api/mail/attachments/${a.id}/download`, size: a.fileSize, from: 'Mail · ' + (d.senderName || ''),
        thumb: (a.mimeType || '').startsWith('image/') ? `api/mail/attachments/${a.id}/download?inline=true` : null }));
      const canAll = d.canReplyAll && plan(d, true).count > plan(d, false).count;
      // Full layout: the sender's department (never NIK/position), recipients, the body frame, the attachment grid.
      view.src = { kind: 'mail', d, canAll, dept: null };
      view.extras = async () => { view.src.dept = await departmentOf(d.senderId, d.senderName); };
      view.fa = {
        forward: async () => { openIPop(N.targetUrl + '&forward=1'); closeOut('open'); },
        read: async b => saveRead(b, async () => [await api('POST', `api/mail/${mid}/read`), await markRead()]),
      };
      view.reply = { rich: true, attach: true, placeholder: 'Write your reply…' };
      // Reply | Forward · Open · Mark as read (with Reply all: Reply all · Mark as read · More → Forward, Open)
      view.tools = [
        { label: IC('reply') + 'Reply', cls: 'p', reply: true },
        ...(canAll ? [{ label: IC('reply-all') + 'Reply all', reply: true, all: true }] : []),
        { label: IC('forward') + 'Forward', more: true, run: async () => { openIPop(N.targetUrl + '&forward=1'); closeOut('open'); } },
        { ...openTool('Open'), more: true },
        { label: IC('check') + 'Mark as read', run: async b => saveRead(b, async () => [await api('POST', `api/mail/${mid}/read`), await markRead()]) },
      ];
      view.send = async (html, attIds) => {
        const plan = plan(d, view.replyAll);
        if (!plan.to.length) return plan.notice || 'There is no one to send this reply to.';
        const res = await api('POST', 'api/mail/send', {
          subject: /^re:/i.test(d.subject || '') ? d.subject : `Re: ${d.subject || ''}`,
          body: html + quoteOf(d), to: plan.to, cc: plan.cc, bcc: [], attachmentIds: attIds.length ? attIds : null,
          inReplyToId: d.id, threadRootId: d.threadRootId || d.id,
        });
        if (res.ok && res.json?.success !== false) { await api('POST', `api/mail/${mid}/read`); await markRead(); return null; }
        return res.json?.error || res.json?.message || 'Couldn\'t send the reply. Try again.';
      };
      view.done = 'Reply sent';
    }

    // A ticket chat reaches me either on my own ticket (/tickets/{id}) or, as the assigned agent, on an iDesk ticket
    // (/idesk/tickets/{id}, no iPop copy). Both reply into the iDesk chat; "Open in iDesk" always opens the iDesk site.
    const ticketReply = ref => {
      view.reply = { rich: false, placeholder: 'Reply in the ticket chat…', hint: 'Sent to the ticket chat in iDesk' };
      view.send = async text => {
        const res = await api('POST', `api/tickets/${ref}/reply`, { content: text });
        if (res.ok) { await markRead(); return null; }
        return res.json?.message || "Couldn't send the reply. Open the ticket in iDesk to try again.";
      };
      view.done = 'Reply sent';
    };

    // Ticket notification body (TicketNotificationText on the server): "Person · Role · Unit\nwhat happened\n#number".
    // Older notifications ("Ticket title\nWho: “text”", titled "New reply on …") still read: the first line is the title.
    function ticketText() {
      const lines = String(N.body || '').split(String.fromCharCode(10)).map(s => s.trim()).filter(Boolean);
      const number = lines.length > 1 && lines[lines.length - 1].startsWith('#') ? lines.pop() : null;
      if (!number && /^(\d+ )?new (message|reply|messages|replies) on /i.test(N.title || '') && lines.length > 1)
        return { title: lines[0], who: null, sentence: lines.slice(1).join(' '), number: null, legacy: N.title };
      if (lines.length < 2) return { title: N.title, who: null, sentence: lines[0] || '', number };
      const [name, ...sub] = lines[0].split(' · ');
      return { title: N.title, who: { name, sub: sub.join(' · ') }, sentence: lines.slice(1).join(' '), number };
    }
    // "Rizky: “text” · 3 new messages" → { from: 'Rizky', text: 'text' }
    const chatOf = s => { const q = /^([^:“]{1,60}): “([\s\S]*)”(?: · \d+ new \w+)?$/.exec(s || ''); return q ? { from: q[1], text: q[2] } : null; };
    const TK_STEPS = ['Open', 'In progress', 'Resolved', 'Closed'];
    const tkStep = s => ({ TODO: 0, IN_PROGRESS: 1, WAITING_VENDOR: 1, RESOLVED: 2, CLOSED: 3 })[s];
    const tkProg = n => n == null ? '' : `<div class="tk-prog">${TK_STEPS.map((s, i) => `<span class="${i < n ? 'd' : i === n ? 'c' : ''}">${s}</span>`).join('')}</div>`;
    const tkIcon = (type, s) => /^Reopened/.test(s) ? 'rotate-ccw' : ({ 'ticket.resolved': 'circle-check', 'ticket.closed': 'lock', 'ticket.assigned': 'user-round-check',
      'ticket.visit_changed': 'calendar', 'ticket.send_failed': 'circle-alert', 'ticket.sent': 'send' })[type] || 'circle-dot';
    const tkEvent = (type, s) => s ? `<div class="tk-ev">${IC(tkIcon(type, s))}<div>${esc(s)}</div></div>` : '';
    const tkChat = (name, me, at, text) => `<div class="tk-ch ${me ? 'me' : ''}"><span class="av" style="background:${avatarColor(name)}">${esc(initials(name))}</span><div class="sel"><b>${esc(me ? 'You' : (name || 'ICT').split(' ')[0])}${at ? ' · ' + esc(timeShort(at)) : ''}</b>${esc(text)}</div></div>`;
    const human = v => String(v || '').toLowerCase().replace(/_/g, ' ').replace(/^./, c => c.toUpperCase());
    const openIdesk = url => ({ label: IC('arrow-up-right') + 'Open in iDesk', run: async () => { if (url) post({ type: 'openUrl', url }); else openIPop(N.targetUrl); await markRead(); closeOut('open'); } });
    const readAll = { ...readTool, label: IC('check-check') + 'Mark as read' };

    async function tickets() {
      const x = ticketText();
      const chat = N.eventType === 'ticket.message_created';
      const agentTid = id(new RegExp('^/idesk/tickets/' + G));
      if (agentTid) {
        // Technician side: the reporter, what happened, the number. No iPop copy of the ticket to fetch.
        view.title = x.title;
        view.who = x.who;
        view.chips = [x.number && { t: x.number }, x.legacy && { t: x.legacy }].filter(Boolean);
        const c = chat && chatOf(x.sentence);
        view.body = `<div class="tk">${c ? tkChat(x.who?.name || c.from, false, N.at, c.text) : tkEvent(N.eventType, x.sentence)}</div>`;
        ticketReply(agentTid);
        view.src = { kind: 'ticket', t: null, x, c };
        view.fa = { idesk: openIdesk(null).run };
        const replyFirst = chat || /^Reopened/.test(x.sentence);
        const open = { ...openIdesk(null), cls: replyFirst ? '' : 'p' };
        const reply = { label: IC('reply') + 'Reply', cls: replyFirst ? 'p' : '', reply: true };
        view.tools = replyFirst ? [reply, open, readAll] : [open, reply, readAll];
        return true;
      }
      const tid = id(new RegExp('^/tickets/' + G));
      if (!tid) return false;
      // peek: showing the popup isn't reading it; Mark read / Reply / Open do that.
      const [r, m] = await Promise.all([api('GET', `api/tickets/${tid}`), api('GET', `api/tickets/${tid}/messages?peek=1`)]);
      if (!r.ok) return false;
      const t = r.json;
      view.title = t.title;
      const msgs = (m.ok && m.json?.messages) || [];
      const pic = t.assignee?.name || null;
      // The PIC (the line the server wrote says "Your PIC · <unit>"); before anyone picks it up, whoever wrote last.
      const last = msgs.filter(y => !y.mine).slice(-1)[0];
      view.who = pic ? { name: pic, sub: x.who && x.who.name === pic ? x.who.sub : 'Your PIC · ' + (t.moduleName || 'ICT') }
        : x.who && x.who.sub !== 'Not assigned yet' ? x.who
        : last ? { name: last.sender, sub: t.moduleName || 'ICT' } : x.who;
      view.chips = [t.ticketNumber && { t: '#' + t.ticketNumber }, t.priority && { t: human(t.priority) },
        t.visit && { t: 'Visit ' + new Date(t.visit.start).toLocaleString([], { weekday: 'short', day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' }) }].filter(Boolean);
      const chats = msgs.slice(-3).map(y => tkChat(y.mine ? (ME || 'You') : y.sender, y.mine, y.createdAt, y.content)).join('');
      const sentence = chat ? '' : x.sentence;
      view.body = `<div class="tk">${tkProg(tkStep(t.status))}${tkEvent(N.eventType, sentence)}`
        + (chats ? `<div class="tk-chats">${chats}</div>` : !sentence ? `<p class="txt sel">${esc(t.description || x.sentence)}</p>` : '')
        + `</div>`;
      const url = t.url || m.json?.url;
      if (t.ticketNumber) ticketReply(tid);
      const reply = view.reply ? [{ label: IC('reply') + 'Reply', reply: true }] : [];
      // No confirm endpoint in the iPop ticket API: confirming happens in iDesk (as on the web Tickets page).
      const confirm = t.status === 'RESOLVED' && { ...openIdesk(url), label: IC('check') + 'Confirm in iDesk', cls: 'p' };
      view.src = { kind: 'ticket', t, msgs, x, confirm: !!confirm };
      view.fa = { idesk: openIdesk(url).run, confirm: openIdesk(url).run };
      view.tools = confirm ? [confirm, ...reply, { ...openIdesk(url), label: IC('arrow-up-right') + 'Open' }, readAll]
        : chat && view.reply ? [{ ...reply[0], cls: 'p' }, openIdesk(url), readAll]
        : [{ ...openIdesk(url), cls: 'p' }, ...reply, readAll];
    }

    async function calendar() {
      const url = N.targetUrl || '';
      const meetingId = id(new RegExp('meeting=' + G));
      const eventId = id(new RegExp('event=' + G));
      const joinKey = (url.match(/join=([A-Za-z0-9_-]+)/) || [])[1];
      let mt = null, ev = null;
      if (meetingId) { const r = await api('GET', `api/meetings/${meetingId}`); if (r.ok) mt = r.json; }
      if (!mt && eventId) {
        const r = await api('GET', `api/calendar/events/${eventId}`);
        if (r.ok) { ev = r.json; if (ev.meetingId) { const r2 = await api('GET', `api/meetings/${ev.meetingId}`); if (r2.ok) mt = r2.json; } }
      }
      const src = mt || ev;
      if (src) {
        view.title = src.title;
        const s = new Date(src.startAt), e = new Date(src.endAt);
        const hm = d => d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
        view.chips = [{ t: `${s.toLocaleDateString([], { weekday: 'short', day: 'numeric', month: 'short' })} · ${hm(s)} – ${hm(e)}`, st: true },
          // Where: Location ("SJA Hall · Kalosi", "Ruang Rapat Lt. 2"). MeetingDto.RoomName is the LiveKit room id, never shown.
          src.location && { t: src.location },
          src.attendees?.length && { t: `${src.attendees.length} people` }].filter(Boolean);
        const notes = mt?.description || mt?.agenda || ev?.notes;
        view.body = `<p class="txt sel">${esc(notes || N.body)}</p>`;
        view.who = src.ownerName || mt?.organizerName ? { name: src.ownerName || mt.organizerName, sub: 'Organizer' } : null;
      }
      const key = joinKey || mt?.roomKey || ev?.roomKey;
      const link = mt?.link || ev?.link;
      const canJoin = key || link;
      const invited = mt && mt.myResponse !== undefined && mt.myResponse !== 'organizer'
        && (mt.attendees || []).some(a => (a.nik || '').toLowerCase() === (NIK || '').toLowerCase()) && (mt.organizerNik || '').toLowerCase() !== (NIK || '').toLowerCase();
      if (src) view.src = { kind: 'meeting', mt, ev, key, link, canJoin: !!canJoin, invited };
      view.fa = { join: async () => { if (key) openIPop(`/calls?tab=rooms&join=${key}`); else post({ type: 'openUrl', url: link }); await markRead(); finish('Joining…', 'join'); } };
      view.tools = [
        ...(canJoin ? [{ label: IC('video') + 'Join now', cls: 'p', run: async () => { if (key) openIPop(`/calls?tab=rooms&join=${key}`); else post({ type: 'openUrl', url: link }); await markRead(); finish('Joining…', 'join'); } }] : []),
        ...(mt && invited && mt.myResponse !== 'accept' && !canJoin ? [{ label: IC('check') + 'Accept', cls: 'p', run: () => rsvp(mt.id, 'accept', 'Accepted') }] : []),
        snoozeTool(true),
        openTool(!canJoin && !(mt && invited && mt.myResponse !== 'accept') ? 'Open in iPop' : 'Open', N.targetUrl, !canJoin && !(mt && invited && mt.myResponse !== 'accept')),
        ...(mt && invited && mt.myResponse !== 'decline' ? [{ label: IC('x') + 'Decline', cls: 'r', run: () => rsvp(mt.id, 'decline', 'Declined') }] : []),
      ];
      view.done = 'Done';
    }
    async function rsvp(mid, response, text) {
      const r = await api('POST', `api/meetings/${mid}/rsvp`, { response });
      if (r.ok) { await markRead(); finish(text, response); } else snack(r.json?.message || 'Couldn\'t send your answer. Try again.');
    }

    async function news() {
      const pid = id(new RegExp('^/news/' + G)) || id(new RegExp('post=' + G));
      if (!pid) return false;
      const r = await api('GET', `api/news/${pid}`);
      if (!r.ok) return false;
      const p = r.json;
      view.title = p.title;
      view.who = { name: p.authorName, sub: p.type === 'memo' ? 'Memo' : p.type === 'condolence' ? 'Condolence' : 'News' };
      if (p.requiresAcknowledgement) view.chips.push({ t: p.isAcknowledged ? 'Acknowledged' : 'Please acknowledge', st: true });
      let cover = '', coverPath = null;
      if (p.coverMediaId) {
        const m = await api('GET', `api/news/composer/posts/${pid}/media`);
        const it = m.ok && (m.json || []).find(x => x.mediaId === p.coverMediaId);
        const src = it && (it.posterUrl || it.streamUrl);
        if (src) { coverPath = src.replace(/^\//, ''); cover = `<img class="img" data-img data-src="${esc(coverPath)}" alt="">`; }
      }
      // Full layout: cover, byline, the article, acknowledgement counts (NewsDetailDto.AckCount/AckTotal), attachments.
      view.src = { kind: 'news', p, coverPath, dept: null };
      view.extras = async () => {
        const [dept, url] = await Promise.all([departmentOf(p.authorId, p.authorName), coverPath ? image(coverPath) : null]);
        view.src.dept = dept; view.src.coverUrl = url || null;
      };
      view.fullFiles = (p.attachments || []).map(a => ({ name: a.fileName, path: `api/attachments/${a.id}`, size: a.size, from: 'News · ' + (p.title || ''),
        thumb: (a.contentType || '').startsWith('image/') ? `api/attachments/${a.id}` : null }));
      view.fa = {
        ack: async b => {
          const a = await api('POST', `api/news/${pid}/acknowledge?contentVersion=${p.contentVersion ?? 1}`);
          if (!a.ok) return failSnack(a.status === 409 ? 'The memo was updated — open it in iPop to read the new version.' : "Couldn't acknowledge. Try again.");
          await api('POST', `api/notifications/v1/notifications/${N.id}/acknowledge`);
          p.isAcknowledged = true; p.ackCount = (p.ackCount || 0) + 1;
          const n = b.closest('.ackbar'), num = n.querySelector('[data-ackn]'), bar = n.querySelector('[data-ackbar]');
          if (num) { num.textContent = `${p.ackCount.toLocaleString('en-US')} of ${p.ackTotal.toLocaleString('en-US')}`; num.classList.add('tick'); }
          if (bar && p.ackTotal) bar.style.setProperty('--w', Math.min(100, p.ackCount / p.ackTotal * 100) + '%');
          b.outerHTML = `<button class="btn" disabled>${IC('check')}Acknowledged</button>`;
          okSnack('Thanks — ' + (p.type === 'memo' ? 'the sender' : 'HC') + ' can see you acknowledged');
        },
      };
      view.html = p.bodyFormat === 'html' ? p.body : null;
      view.body = (view.html ? '<iframe data-mail sandbox="allow-same-origin" title="Post"></iframe>' : `<p class="txt sel">${esc(p.body)}</p>`) + cover;
      view.more = 'Read full article';
      view.tools = [
        ...(p.requiresAcknowledgement && !p.isAcknowledged ? [{ label: IC('check-check') + "I've read it", cls: 'p', run: async () => {
          const a = await api('POST', `api/news/${pid}/acknowledge?contentVersion=${p.contentVersion ?? 1}`);
          if (a.ok) { await api('POST', `api/notifications/v1/notifications/${N.id}/acknowledge`); finish('Acknowledged', 'ack'); }
          else snack(a.status === 409 ? 'The memo was updated — open it in iPop to read the new version.' : 'Couldn\'t acknowledge. Try again.');
        } }] : []),
        openTool(p.requiresAcknowledgement && !p.isAcknowledged ? 'Open' : 'Open in iPop', null, !(p.requiresAcknowledgement && !p.isAcknowledged)),
        ...(p.requiresAcknowledgement && !p.isAcknowledged ? [] : [readTool]),
      ];
    }

    async function projects() {
      const tid = id(new RegExp('task=' + G));
      if (!tid) return false;
      const r = await api('GET', `api/projects/tasks/${tid}`);
      if (!r.ok) return false;
      const t = r.json.task || r.json;
      view.title = t.title || N.title;
      view.chips = [{ t: statusName(t.status), st: true }, t.dueDate && { t: 'Due ' + new Date(t.dueDate).toLocaleDateString([], { day: 'numeric', month: 'short' }) }, t.priority && { t: t.priority }].filter(Boolean);
      const desc = d => `<p class="txt sel" style="margin-top:10px;color:var(--ink-3)">${esc(d)}</p>`;
      view.body = `<p class="txt sel">${esc(N.body)}</p>` + (t.description ? desc(t.description.slice(0, 600)) : '');
      // Full layout: task card, checklist (= subtasks), comments. Both lists are fetched only once maximised.
      view.src = { kind: 'project', t, subs: [], comments: [] };
      view.extras = async () => {
        const [c, st] = await Promise.all([api('GET', `api/projects/tasks/${tid}/comments`),
          t.subtaskCount && t.projectId ? api('GET', `api/projects/${t.projectId}/tasks?parentId=${tid}`) : Promise.resolve({ ok: false })]);
        if (c.ok && Array.isArray(c.json)) view.src.comments = c.json.filter(x => !x.parentCommentId).concat(c.json.filter(x => x.parentCommentId)).sort((a, b) => new Date(a.createdAt) - new Date(b.createdAt));
        if (st.ok && Array.isArray(st.json)) view.src.subs = st.json;
      };
      view.fa = {
        taskdone: async b => {
          // Task stages are todo | doing | review | done (ProjectService.MoveTaskAsync); "in_progress" is rejected.
          const done = t.status === 'done', next = done ? 'doing' : 'done';
          const res = await api('POST', `api/projects/tasks/${tid}/move`, { status: next });
          if (!res.ok) return failSnack(res.json?.message || "Couldn't update the task.");
          t.status = next;
          b.classList.toggle('on', !done); b.title = !done ? 'Done' : 'Mark done';
          b.closest('[data-taskhead]').classList.toggle('isdone', !done);
          const pill = document.querySelector('[data-stpill]'); if (pill) { pill.className = 'stpill ' + (!done ? 'dn' : 'prog'); pill.textContent = !done ? 'Done' : 'In progress'; }
          if (!done) await markRead();
          okSnack(!done ? 'Task done' : 'Task reopened');
        },
      };
      view.reply = { rich: false, placeholder: 'Write a comment…', hint: 'Comment on the task' };
      view.send = async text => {
        const res = await api('POST', `api/projects/tasks/${tid}/comments`, { content: text });
        if (res.ok) { await markRead(); return null; }
        return res.json?.message || 'Couldn\'t add the comment. Try again.';
      };
      view.done = 'Comment added';
      view.tools = [
        { label: IC('reply') + 'Reply', cls: 'p', reply: true },
        ...(t.status !== 'done' ? [{ label: IC('circle-check') + 'Mark as done', run: async () => {
          const res = await api('POST', `api/projects/tasks/${tid}/move`, { status: 'done' });
          if (res.ok) { await markRead(); finish('Marked done', 'done'); } else snack(res.json?.message || 'Couldn\'t update the task.');
        } }] : []),
        openTool('Open'),
        readTool,
      ];
    }
    const statusName = s => ({ todo: 'To do', doing: 'In progress', in_progress: 'In progress', review: 'In review', done: 'Done' }[s] || s || 'Task');

    async function notes() {
      const pid = id(new RegExp('^/notes/' + G));
      if (!pid) return false;
      view.tools = [openTool('Open in iPop', null, true), readTool];
      view.src = { kind: 'notes', th: null };
      if (!/comment|mention/.test(N.eventType)) return;
      const r = await api('GET', `api/notes/${pid}/threads`);
      const threads = (r.ok && r.json) || [];
      const open = threads.filter(t => !t.resolvedAt && t.comments?.length)
        .sort((a, b) => new Date(b.comments[b.comments.length - 1].createdAt) - new Date(a.comments[a.comments.length - 1].createdAt));
      const th = open[0];
      if (!th) return;
      const last = th.comments[th.comments.length - 1];
      view.who = { name: last.authorName, sub: th.quote ? `on “${th.quote.slice(0, 60)}”` : 'commented' };
      const list = cs => `<div class="msg-list">${cs.map(c => `<div class="msg-it sel"><b>${esc(c.authorName)}</b><small>${esc(timeShort(c.createdAt))}</small><p>${esc(c.body)}</p></div>`).join('')}</div>`;
      view.body = list(th.comments.slice(-3));
      view.src = { kind: 'notes', th };
      view.reply = { rich: false, placeholder: 'Reply to the comment…', hint: 'Reply in the comment thread' };
      view.send = async text => {
        const res = await api('POST', `api/notes/${pid}/threads/${th.id}/replies`, { body: text });
        if (res.ok) { await markRead(); return null; }
        return res.json?.message || 'Couldn\'t reply. Try again.';
      };
      view.done = 'Reply added';
      view.tools = [{ label: IC('reply') + 'Reply', cls: 'p', reply: true }, openTool('Open'), readTool];
    }

    // Chat (1.5.0): a leader's / VIP's message or an emergency opens as a window: the last messages + inline reply.
    async function chat() {
      const room = id(new RegExp('^/chat/' + G));
      if (!room) return false;
      const markChat = () => api('POST', 'api/notifications/v1/read-by-target', { kind: 'chat', id: room });
      view.tools = [openTool('Open chat', null, true), readTool];
      const r = await api('GET', `api/chat/rooms/${room}/messages?page=1&pageSize=8`);
      const items = (r.ok && (r.json?.items || r.json?.Items)) || [];
      if (items.length) {
        const last = items.filter(x => !x.isDeleted && x.type !== 'system');
        const them = last.filter(x => x.senderNik !== NIK).slice(-1)[0];
        if (them) view.who = { name: them.senderName, sub: N.leader ? (N.leader === 'VIP' ? 'VIP' : 'Your leader · ' + N.leader) : N.title };
        const one = x => `<div class="msg-it sel ${x.senderNik === NIK ? 'me' : ''}"><b>${esc(x.senderNik === NIK ? 'You' : x.senderName)}</b><small>${esc(timeShort(x.createdAt))}</small><p>${esc(app.plainChat(x.content) || (x.attachments?.length ? '📎 ' + x.attachments.map(a => a.fileName).join(', ') : ''))}</p></div>`;
        view.body = `<div class="msg-list">${last.slice(-3).map(one).join('')}</div>`;
        view.files = last.slice(-3).flatMap(x => (x.attachments || []).map(a => ({ name: a.fileName, path: `api/chat/attachments/${a.id}/download`, size: a.fileSize, from: 'Chat · ' + (x.senderName || '') })));
      }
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
          const other = rm.json.type === 'dm' ? (rm.json.members || []).find(m => (m.nik || '').toLowerCase() !== (NIK || '').toLowerCase()) : null;
          if (other) view.src.dept = await departmentOf(other.userId, other.name);
        }
      };
      view.fa = {
        open: async () => { openIPop(N.targetUrl); await markChat(); closeOut('open'); },
        read: async b => saveRead(b, markChat),
      };
      view.reply = { rich: false, placeholder: 'Reply…', hint: 'Sent to the chat' };
      view.send = async text => {
        const res = await api('POST', `api/chat/rooms/${room}/messages`, { content: text, idempotencyKey: crypto.randomUUID() });
        if (res.ok) { await markChat(); return null; }
        return res.json?.message || "Couldn't send the reply. Open the chat to try again.";
      };
      view.done = 'Reply sent';
      view.tools = [
        { label: IC('reply') + 'Reply', cls: 'p', reply: true },
        { label: IC('arrow-up-right') + 'Open chat', run: async () => { openIPop(N.targetUrl); await markChat(); closeOut('open'); } },
        { label: IC('check') + 'Mark as read', run: async b => saveRead(b, markChat) },
        ...(N.tier === 'act' ? [snoozeTool(false)] : []),
      ];
    }

    async function calls() {
      view.fa = { callback: async () => { openIPop('/calls?tab=recents'); await markRead(); closeOut('call'); } };
      view.tools = [
        { label: IC('phone') + 'Call back', cls: 'p', run: async () => { openIPop('/calls?tab=recents'); await markRead(); closeOut('call'); } },
        openTool('Open', '/calls?tab=recents'), readTool,
      ];
    }

    return { mail, tickets, calendar, news, projects, notes, calls, chat };
  }
  window.popupLoaders = { make, replyPlan };
})();
