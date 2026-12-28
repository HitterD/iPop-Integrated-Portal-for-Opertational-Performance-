// Keyboard kit (mockup v5, BIGIS 71): the same look, but every click-only control also works from the keyboard.
//  - .sw switches become role="switch" (Tab, Space/Enter, aria-checked kept in sync with .on);
//  - [role=button]/[role=switch]/[role=checkbox]/[role=option] that are not real buttons answer Space/Enter;
//  - kbd.keepFocus(root, keyOf): after root is redrawn (innerHTML), focus returns to the "same" control;
//  - kbd.confirm({...}): a small confirmation dialog (.dlg from remote-v3.css) with a focus trap, Escape closes it only;
//  - kbd.tabs(list, items): roving tab stops for a vertical list (↑/↓/Home/End move, Enter/Space open).
(function () {
  const ACT = '[role=button],[role=switch],[role=checkbox],[role=option],[role=tab],[role=row]';

  function nameOf(sw) {
    const row = sw.closest('.row, .srow, .r, label'); if (!row) return '';
    const t = row.querySelector('.t, .t1') || row;
    return ((t.childNodes[0] && t.childNodes[0].textContent) || t.textContent || '').trim().slice(0, 80);
  }
  function syncSwitches(root) {
    (root || document).querySelectorAll('.sw').forEach(s => {
      if (s.closest('[role=switch]') && s.closest('[role=switch]') !== s) return; // the label is the switch
      if (s.getAttribute('role') !== 'switch') { s.setAttribute('role', 'switch'); if (!s.hasAttribute('tabindex')) s.tabIndex = 0; }
      if (!s.hasAttribute('aria-label')) { const n = nameOf(s); if (n) s.setAttribute('aria-label', n); }
      const on = String(s.classList.contains('on'));
      if (s.getAttribute('aria-checked') !== on) s.setAttribute('aria-checked', on);
    });
    // Segmented pills say which one is chosen.
    (root || document).querySelectorAll('.pill3 button').forEach(b => {
      const on = String(b.classList.contains('on')); if (b.getAttribute('aria-pressed') !== on) b.setAttribute('aria-pressed', on);
    });
  }
  let pending = false;
  new MutationObserver(() => {
    if (pending) return; pending = true;
    requestAnimationFrame(() => { pending = false; syncSwitches(); });
  }).observe(document.documentElement, { childList: true, subtree: true, attributes: true, attributeFilter: ['class'] });
  document.addEventListener('DOMContentLoaded', () => syncSwitches());

  document.addEventListener('keydown', e => {
    if (e.defaultPrevented || (e.key !== ' ' && e.key !== 'Enter')) return;
    const t = e.target;
    if (!t || !t.matches || !t.matches(ACT)) return;
    // Real buttons and fields already answer the keyboard; so does a link with an href.
    if (/^(BUTTON|INPUT|SELECT|TEXTAREA)$/.test(t.tagName) || (t.tagName === 'A' && t.hasAttribute('href'))) return;
    if (t.getAttribute('aria-disabled') === 'true') return;
    e.preventDefault(); t.click();
  });

  // Focus comes back to the same control after a redraw. keyOf(el) returns a selector inside root (or null).
  function keepFocus(root, keyOf) {
    let key = null, el = null;
    root.addEventListener('focusin', e => { key = keyOf(e.target); el = e.target; });
    new MutationObserver(() => {
      if (!key || !el || el.isConnected) return;
      const a = document.activeElement;
      if (a && a !== document.body && root.contains(a)) return;
      const next = root.querySelector(key);
      if (next) { el = next; next.focus({ preventScroll: true }); }
    }).observe(root, { childList: true, subtree: true });
  }
  const keyById = el => el.id ? '#' + CSS.escape(el.id)
    : el.dataset && el.dataset.v && el.parentElement && el.parentElement.id ? `#${CSS.escape(el.parentElement.id)} [data-v="${CSS.escape(el.dataset.v)}"]`
    : el.dataset && el.dataset.k ? `[data-k="${CSS.escape(el.dataset.k)}"]`
    : el.dataset && el.dataset.id ? `[data-id="${CSS.escape(el.dataset.id)}"]` : null;

  // Tab stays inside the dialog, Escape closes the dialog only (never the window).
  function trap(dlg, onEscape) {
    const h = e => {
      if (!dlg.isConnected) { window.removeEventListener('keydown', h, true); return; }
      if (e.key === 'Escape') { e.stopPropagation(); e.preventDefault(); onEscape(); return; }
      if (e.key !== 'Tab') return;
      const f = [...dlg.querySelectorAll('button, input, select, textarea, [tabindex="0"]')].filter(x => !x.disabled && x.offsetParent !== null);
      if (!f.length) return;
      const i = f.indexOf(document.activeElement);
      if (e.shiftKey && i <= 0) { e.preventDefault(); f[f.length - 1].focus(); }
      else if (!e.shiftKey && (i === f.length - 1 || i < 0)) { e.preventDefault(); f[0].focus(); }
    };
    window.addEventListener('keydown', h, true);
    return () => window.removeEventListener('keydown', h, true);
  }

  // A confirmation (same .dlg look as Devices). Resolves true on OK, false on Cancel / Escape / outside click.
  function confirm({ icon = 'circle-alert', tone = 'var(--danger)', title, text, ok = 'OK', cancel = 'Cancel', host = document.body }) {
    return new Promise(res => {
      const opener = document.activeElement;
      const dg = document.createElement('div');
      dg.className = 'dlg kdlg'; dg.setAttribute('role', 'alertdialog'); dg.setAttribute('aria-modal', 'true'); dg.setAttribute('aria-labelledby', 'kdlgT');
      dg.innerHTML = `<div class="dlgbox"><div class="ic" style="background:${tone}">${IC(icon)}</div><h3 id="kdlgT">${app.esc(title)}</h3>${text ? `<p>${app.esc(text)}</p>` : ''}`
        + `<div class="acts"><button type="button" data-no>${app.esc(cancel)}</button><button type="button" class="p" style="background:${tone}" data-ok>${app.esc(ok)}</button></div></div>`;
      host.appendChild(dg); window.icons && window.icons();
      let untrap = () => { };
      const done = v => { untrap(); dg.remove(); if (opener && opener.isConnected && opener.focus) opener.focus(); res(v); };
      dg.querySelector('[data-no]').onclick = () => done(false);
      dg.querySelector('[data-ok]').onclick = () => done(true);
      dg.addEventListener('click', e => { if (e.target === dg) done(false); });
      untrap = trap(dg, () => done(false));
      dg.querySelector('[data-no]').focus();
    });
  }

  // Roving tab stop: only the current item is in the Tab order; arrows move, Enter/Space open.
  function tabs(list, itemSel, { role = 'tab', current = '.on', open = el => el.click() } = {}) {
    const items = () => [...list.querySelectorAll(itemSel)].filter(x => x.offsetParent !== null || x.classList.contains('on'));
    const sync = () => {
      const all = items(); if (!all.length) return;
      const cur = all.find(x => x.matches(current)) || all[0];
      all.forEach(x => {
        if (role) x.setAttribute('role', role);
        if (role === 'tab' || role === 'option') x.setAttribute('aria-selected', String(role === 'tab' ? x === cur : x.matches(current)));
        const ti = x === cur ? '0' : '-1';
        if (x.getAttribute('tabindex') !== ti) x.tabIndex = +ti;
      });
    };
    sync();
    new MutationObserver(sync).observe(list, { childList: true, subtree: true, attributes: true, attributeFilter: ['class'] });
    list.addEventListener('keydown', e => {
      const all = items(), i = all.indexOf(e.target); if (i < 0) return;
      if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); open(e.target); return; }
      let j = { ArrowDown: i + 1, ArrowUp: i - 1, Home: 0, End: all.length - 1 }[e.key];
      if (j === undefined) return;
      e.preventDefault(); j = Math.max(0, Math.min(all.length - 1, j));
      all.forEach(x => { x.tabIndex = -1; }); all[j].tabIndex = 0; all[j].focus(); all[j].scrollIntoView({ block: 'nearest' });
      if (role === 'tab') open(all[j]);
    });
    return { sync };
  }

  window.kbd = { syncSwitches, keepFocus, keyById, trap, confirm, tabs };
})();
