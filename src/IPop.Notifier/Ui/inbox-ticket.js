// iDesk ticket in the Inbox reading pane (mockup v5, BIGIS 71): facts card (Status, Priority, SLA due, Category, Unit,
// Reported), description and the latest comment, from GET api/idesk/tickets/{id} (the server answers only people who
// may see the ticket). Same card look as the person card; nothing here marks anything read.
(function () {
  const esc = s => window.app.esc(s);
  const clock = iso => new Date(iso).toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' });
  function day(iso, now = new Date()) {
    const d = new Date(iso), y = new Date(now); y.setDate(y.getDate() - 1);
    return d.toDateString() === now.toDateString() ? 'Today' : d.toDateString() === y.toDateString() ? 'Yesterday'
      : d.toLocaleDateString('en-GB', { day: 'numeric', month: 'short' });
  }
  // "2 h 5 min left" / "40 min overdue"; soon = under an hour left (shown orange like overdue).
  function left(due, now = Date.now()) {
    const ms = new Date(due) - now, late = ms < 0, m = Math.round(Math.abs(ms) / 60e3);
    const t = m >= 60 ? `${Math.floor(m / 60)} h ${m % 60} min` : `${m} min`;
    return { late, soon: !late && ms < 3600e3, text: late ? `${t} overdue` : `${t} left` };
  }
  const STATUS = { 'new': 'new', 'todo': 'new', 'open': 'new', 'in progress': 'rep', 'waiting vendor': 'rep', 'resolved': 'res', 'closed': 'res' };
  const statusClass = s => STATUS[String(s || '').toLowerCase()] || 'rep';

  function factsHtml(t) {
    const d = t.slaDue ? left(t.slaDue) : null, hot = d && (d.late || d.soon);
    const pri = /^(high|critical|urgent)$/i.test(t.priority || '') ? `<span class="chip act">${esc(t.priority)}</span>` : `<span class="t">${esc(t.priority || '—')}</span>`;
    const fact = (label, html) => `<div><small>${label}</small><b>${html}</b></div>`;
    return `<div class="tfacts">`
      + fact('Status', `<span class="tchip ${statusClass(t.status)}"><i></i>${esc(t.status)}</span>`)
      + fact('Priority', pri)
      + (t.slaDue ? `<div><small>SLA due</small><b class="${hot ? 'late' : ''}"><span class="t">${esc(day(t.slaDue))} ${esc(clock(t.slaDue))}</span><span class="left${hot ? ' late' : ''}">${esc(d.text)}</span></b></div>` : '')
      + (t.category ? fact('Category', `<span class="t" title="${esc(t.category)}">${esc(t.category)}</span>`) : '')
      + (t.unit ? fact('Unit', `<span class="t" title="${esc(t.unit)}">${esc(t.unit)}</span>`) : '')
      + fact('Reported', `<span class="t">${esc(day(t.createdAt))} ${esc(clock(t.createdAt))}</span>`)
      + `</div>`;
  }
  const descHtml = t => t.description ? `<div class="sect tdesc">${IC('file-text')}Description</div><div class="rbody sel tdesc"><p>${esc(t.description)}</p></div>` : '';
  // bubble(x) is the reading pane's own chat bubble.
  const commentHtml = (t, bubble) => t.lastComment
    ? `<div class="sect tcom">${IC('messages-square')}Latest comment</div><div class="tcom">${bubble({ name: t.lastComment.sender || 'iDesk', me: !!t.lastComment.mine, text: t.lastComment.content, at: t.lastComment.createdAt, atts: t.lastComment.attachments || [] })}</div>`
    : '';

  window.inboxTicket = { factsHtml, descHtml, commentHtml, left, day };
})();
