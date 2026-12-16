// ICT / Admin: signed-in PCs (BIGIS #8 v3, mockup ipop-remote-v3 png/20, 21, 33): remote ID, monitors, display name
// and group (Admin), Remote help / View only, Admin cards (devices-admin.js), session log with Admin changes.
// While an Admin types in a field the detail is not redrawn (the 30 s reload only refreshes the list on the left).
(function () {
  const { api, esc, post } = window.app;
  const $ = s => document.querySelector(s);
  let rows = [], sel = null, t, me = { isAdmin: false, canRemote: false }, groups = [];
  $('[data-min]').innerHTML = ICON.min; $('[data-max]').innerHTML = ICON.max; $('[data-close]').innerHTML = ICON.x;
  $('[data-min]').onclick = () => post({ type: 'minimize' });
  $('[data-close]').onclick = () => post({ type: 'close' });
  $('#q').oninput = () => { clearTimeout(t); t = setTimeout(load, 250); };
  $('#openRemote').onclick = () => post({ type: 'openRemote' });
  const fmtId = id => id && id.length === 9 ? `${id.slice(0, 3)} ${id.slice(3, 6)} ${id.slice(6)}` : (id || '');
  const firstIp = d => (d.localIps || '').split(',')[0] || d.remoteIp || '';
  const ago = iso => { const s = (Date.now() - new Date(iso)) / 1000; return s < 90 ? 'just now' : s < 3600 ? Math.round(s / 60) + ' min ago' : s < 86400 ? Math.round(s / 3600) + ' h ago' : Math.round(s / 86400) + ' d ago'; };
  const label = d => d.alias || d.machineName;
  const locked = d => d.lockedUntil && new Date(d.lockedUntil) > new Date();
  const typing = () => document.activeElement && $('#detail').contains(document.activeElement) && document.activeElement.matches('input, select');

  const badge = d => d.conflict ? '<span class="ua conf">Conflicting device reports</span>'
    : d.excluded ? '<span class="ua" style="color:var(--danger);background:var(--danger-soft)">EXCLUDED</span>'
    : locked(d) ? '<span class="ua" style="color:var(--danger);background:var(--danger-soft)">LOCKED</span>'
    : d.unattended ? '<span class="ua">UNATTENDED</span>' : '';
  const row = (d, i) => `<div class="dev${sel === d.id ? ' on' : ''}${d.excluded ? ' na' : ''}" data-i="${i}" data-id="${esc(d.id)}"><span class="pc${d.excluded ? ' na' : ''}">${IC((d.osVersion || '').includes('Laptop') ? 'laptop' : 'monitor')}<i class="dot ${d.online ? '' : 'off'}"></i></span>
      <span class="m"><b>${esc(label(d))}</b><small>${esc(d.userName)} · ${d.online ? esc(firstIp(d)) : 'last seen ' + esc(ago(d.lastSeenAt))}${d.remoteId ? ` · <span class="mono">${fmtId(d.remoteId)}</span>` : ''}</small></span>${badge(d)}</div>`;

  // v5: loading, failed, stale and empty states each say what happened and offer a way forward.
  const hhmm = d => d.toLocaleTimeString('en-GB', { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }).replace(':', '.');
  const retryBtn = (label = 'Retry') => `<button class="dbtn" data-retry>${IC('refresh-cw')}<span>${label}</span></button>`;
  let goodAt = null, goodQ = null;
  $('#devs').innerHTML = `<div class="dload" aria-busy="true" aria-label="Loading computers">${Array.from({ length: 6 }, () => `<div class="dev"><span class="dsk pc"></span><span class="m"><span class="dsk" style="width:58%"></span><span class="dsk" style="width:82%"></span></span></div>`).join('')}</div>`;
  $('#cnt').textContent = 'Loading computers…';
  $('#devs').addEventListener('click', e => {
    const r = e.target.closest('[data-retry]');
    if (r) { r.classList.add('busy'); r.querySelector('span').textContent = 'Loading…'; load(); return; }
    if (e.target.closest('[data-clear]')) { $('#q').value = ''; load(); $('#q').focus(); }
  });
  function failed(status) {
    if (status === 403) { $('#devs').innerHTML = `<div class="dmsg">${IC('lock')}<b>Only ICT and Administrators can see devices</b></div>`; $('#cnt').textContent = ''; return; }
    // Keep the last list, clearly marked as old; without one say it failed.
    if (goodAt && goodQ === $('#q').value.trim()) {
      $('#devs').classList.add('stale');
      $('#devs').querySelectorAll('.dstale').forEach(x => x.remove());
      $('#devs').insertAdjacentHTML('afterbegin', `<div class="dstale" role="status">${IC('clock-alert')}<span><b>Couldn't refresh</b><small>Showing the list from ${hhmm(goodAt)} · online status may be old</small></span>${retryBtn()}</div>`);
      $('#cnt').textContent = $('#cnt').textContent.replace(/ · not up to date$/, '') + ' · not up to date';
      return;
    }
    $('#devs').innerHTML = `<div class="dmsg err" role="alert">${IC('cloud-off')}<b>Couldn't load the computers</b><small>iPop didn't answer${status ? ' (error ' + status + ')' : ''}. Check the connection, then try again.</small>${retryBtn()}</div>`;
    $('#cnt').textContent = '';
  }
  const emptyHtml = q => q
    ? `<div class="dmsg">${IC('search-x')}<b>No computer matches “${esc(q)}”</b><small>Search by user name, NIK, PC name or IP address.</small><button class="dbtn" data-clear>${IC('x')}Clear search</button></div>`
    : `<div class="dmsg">${IC('monitor-off')}<b>No computers yet</b><small>A PC shows up here after someone signs in to iPop Notifier on it.</small>${retryBtn('Refresh')}</div>`;

  async function load() {
    const q = $('#q').value.trim();
    const r = await api('GET', 'api/notifier/devices' + (q ? '?q=' + encodeURIComponent(q.slice(0, 80)) : ''));
    if (!r.ok) { failed(r.status); return; }
    goodAt = new Date(); goodQ = q; $('#devs').classList.remove('stale');
    rows = r.json || [];
    groups = [...new Set(rows.map(d => d.group).filter(Boolean))].sort();
    const online = rows.filter(d => d.online).length;
    $('#cnt').textContent = `${rows.length} computer${rows.length === 1 ? '' : 's'} · ${online} online`;
    $('#devs').innerHTML = rows.map(row).join('') || emptyHtml(q);
    if (!rows.length) $('#detail').innerHTML = '<div class="empty">Choose a computer</div>';
    const cur = rows.find(d => d.id === sel);
    if (cur && !typing() && !document.querySelector('.dlg')) show(cur);
  }

  // The list is a listbox: Tab into it, ↑/↓/Home/End move, Enter/Space open the PC. The 30 s refresh redraws the
  // list and the detail; keyboard focus comes back to the same row or button.
  kbd.tabs($('#devs'), '.dev[data-id]', { role: 'option' });
  const keyOf = el => el.matches('.dev') && el.dataset.id ? `.dev[data-id="${CSS.escape(el.dataset.id)}"]`
    : el.matches('.upr, .pr') ? `.${el.classList.contains('upr') ? 'upr' : 'pr'}[data-k="${el.dataset.k}"]`
    : el.id ? '#' + CSS.escape(el.id) : el.dataset.a ? `[data-a="${el.dataset.a}"]` : null;
  kbd.keepFocus($('#devs'), keyOf); kbd.keepFocus($('#detail'), keyOf);

  $('#devs').onclick = e => { const el = e.target.closest('.dev[data-id]'); if (!el) return; const d = rows[+el.dataset.i]; sel = d.id; document.querySelectorAll('.dev').forEach(x => x.classList.toggle('on', x === el)); show(d); };

  async function show(d) {
    const canRemote = me.canRemote && d.online && !d.excluded;
    const deptLine = d.department ? ` (${esc(d.department)})` : '';
    const adminKv = me.isAdmin && d.machineId
      ? `<span>Display name</span><span><label class="fld" style="height:34px;max-width:300px;font-size:14px"><input id="alias" maxlength="40" placeholder="${esc(d.machineName)}" value="${esc(d.alias || '')}"><button type="button" data-a="alias" title="Save">${IC('check')}</button></label></span>
         <span>Group</span><span><select id="grp" style="height:32px;border-radius:8px;border:.5px solid var(--sep);background:var(--card);color:var(--ink);padding:0 8px;font-size:13.5px">${[...new Set([d.group, ...groups].filter(Boolean))].map(g => `<option${g === d.group ? ' selected' : ''}>${esc(g)}</option>`).join('')}<option value="__new">New group…</option></select> <small style="color:var(--ink-3)">Shown as a tab in Remote</small></span>`
      : `<span>Group</span><span>${esc(d.group || '—')}</span>`;
    $('#detail').innerHTML = `<h3>${esc(label(d))}</h3><div class="sub">${d.alias ? esc(d.machineName) + ' · ' : ''}${d.online ? 'Online · iPop Notifier ' + esc(d.appVersion || '') : 'Offline · last seen ' + esc(ago(d.lastSeenAt))}</div>
      ${d.conflict ? `<div class="urow" style="margin:0 0 14px;color:var(--cal)">${IC('triangle-alert')}<span class="t"><b>Conflicting device reports</b><small>Another Notifier reports the same computer name with a different Windows ID, or this PC is seen from two addresses. Connect by name is blocked until it is checked.</small></span></div>` : ''}
      <div class="kv">${d.remoteId ? `<span>Remote ID</span><span class="sel"><span class="mono" style="font-weight:650">${fmtId(d.remoteId)}</span> <span class="stt" style="margin-left:6px">fixed</span></span>` : ''}<span>User</span><span>${esc(d.userName)}${deptLine}</span>
      <span>IP address</span><span class="sel">${esc(firstIp(d) || '—')}</span>
      <span>Windows</span><span>${esc(d.osVersion || '—')}</span>
      <span>Monitors</span><span>${d.monitors ? esc(d.monitors.split(' + ').length + ' · ' + d.monitors) : '—'}</span>${adminKv}</div>
      <div class="acts"><button class="p" data-a="remote" ${canRemote ? '' : 'disabled'} title="${d.online ? '' : 'The PC is offline'}">${IC('screen-share')}Remote help</button>
        <button data-a="view" ${canRemote ? '' : 'disabled'}>${IC('eye')}View only</button>
        <button data-a="copy">${IC('copy')}Copy IP</button>${d.remoteId ? `<button data-a="cid">${IC('copy')}Copy ID</button>` : ''}</div>
      ${me.isAdmin && d.machineId ? devicesAdmin.cards(d) : `<div class="note">${IC('lock', 'lucide')} Unattended access, allowed actions and exclusions are managed by Administrators.</div>`}
      ${!me.canRemote && me.isAdmin === false ? '<div class="note">Remote help is switched off for your account. Ask an Administrator.</div>' : ''}
      <div class="lbl">Session log · ${esc(d.machineName)}</div><div id="log" class="note">Loading…</div>`;
    const q = s => $('#detail').querySelector(s);
    q('[data-a=copy]').onclick = () => { post({ type: 'copy', text: firstIp(d) }); app.snack('IP copied'); };
    const cid = q('[data-a=cid]'); if (cid) cid.onclick = () => { post({ type: 'copy', text: d.remoteId }); app.snack('ID copied'); };
    q('[data-a=remote]').onclick = () => post({ type: 'remote', deviceId: d.id, mode: 'control' });
    q('[data-a=view]').onclick = () => post({ type: 'remote', deviceId: d.id, mode: 'view' });
    if (me.isAdmin && d.machineId) devicesAdmin.wire(d, q, load);
    devicesAdmin.log(d, q('#log'));
  }

  app.ready();
  // Remote only for people the server says may help (ICT/Admin, not blocked by the policy).
  $('#openRemote').hidden = true;
  api('GET', 'api/notifier/me').then(r => { if (r.ok) me = r.json; $('#openRemote').hidden = !me.canRemote; load(); });
  api('GET', 'api/notifier/remote/policy').then(r => { if (r.ok) devicesAdmin.setPolicy(r.json.policy); });
  setInterval(load, 30000);
})();
