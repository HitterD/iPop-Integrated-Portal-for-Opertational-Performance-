// Calendar page helpers (#109 PR-2): named functions the Blazor components call through JS interop (never eval).
//  - scrollGrid: start position of the Day/Week hour grid
//  - shortcuts: T today, ←/→ period, D/W/M/A view, N new event. Deliberately silent: nothing in the UI mentions them
//  - dragCreate: drag a time range on a day column -> the new-event form opens with it (CalendarWeekGrid.DragCreate)
//  - placeLadder: the settings sheet's access menu opens up or down, wherever it fits (never cut off)
//  - observeMonth: reports the real height of a Month cell so the page can fit as many chips as the cell holds
(function () {
  const root = (window.ipop = window.ipop || {});
  const cal = (root.calendar = root.calendar || {});
  const SLOT_PX = 24; // a 30-minute slot (HourPx 48 / 2)

  cal.scrollGrid = function (id, px) {
    const el = document.getElementById(id);
    if (el) el.scrollTop = px;
  };

  // ── Keyboard shortcuts ──
  let keyHandler = null;
  const typing = (t) => !!t && (t.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(t.tagName) || t.closest('[role="textbox"], [role="combobox"], [role="slider"], [contenteditable="true"]'));

  cal.shortcutsOff = function () {
    if (keyHandler) document.removeEventListener('keydown', keyHandler);
    keyHandler = null;
  };

  cal.shortcuts = function (ref) {
    cal.shortcutsOff();
    keyHandler = function (e) {
      if (e.defaultPrevented || e.ctrlKey || e.metaKey || e.altKey || e.isComposing) return;
      const t = e.target;
      // A focused empty time slot opens "New event" with Enter / Space (it is a role=button div).
      if ((e.key === 'Enter' || e.key === ' ') && t && t.classList && t.classList.contains('cal-slot')) {
        e.preventDefault();
        t.click();
        return;
      }
      if (typing(t)) return;
      // A dialog, sheet or menu owns the keyboard while it is open.
      if (document.querySelector('.cal-drawer, .cs-sheet, .cal-scope, .cal-pop, .confirm-center, [role="dialog"][aria-modal="true"]')) return;
      const key = e.key.length === 1 ? e.key.toLowerCase() : e.key;
      if (!['t', 'd', 'w', 'm', 'a', 'n', 'ArrowLeft', 'ArrowRight'].includes(key)) return;
      e.preventDefault();
      ref.invokeMethodAsync('OnShortcut', key).catch(() => { });
    };
    document.addEventListener('keydown', keyHandler);
  };

  // ── Drag to create ──
  const drags = new Map();

  cal.dragOff = function (id) {
    const d = drags.get(id);
    if (!d) return;
    d.el.removeEventListener('pointerdown', d.down);
    d.el.removeEventListener('focusin', d.focusin);
    d.el.removeEventListener('keydown', d.nav);
    d.cancel();
    drags.delete(id);
  };

  cal.dragCreate = function (id, ref) {
    const el = document.getElementById(id);
    if (!el) return;
    cal.dragOff(id);
    let st = null;
    const slotAt = (col, y) => Math.max(0, Math.min(47, Math.floor((y - col.getBoundingClientRect().top) / SLOT_PX)));
    const hhmm = (slot) => String(Math.floor(slot / 2)).padStart(2, '0') + ':' + (slot % 2 ? '30' : '00');

    const paint = () => {
      if (!st || !st.moved) return;
      const lo = Math.min(st.start, st.cur), hi = Math.max(st.start, st.cur);
      if (!st.sel) {
        st.sel = document.createElement('div');
        st.sel.className = 'cal-dragsel';
        st.col.appendChild(st.sel);
      }
      st.sel.style.top = lo * SLOT_PX + 'px';
      st.sel.style.height = (hi - lo + 1) * SLOT_PX + 'px';
      st.sel.textContent = hhmm(lo) + ' – ' + hhmm(hi + 1);
    };
    const end = () => {
      document.removeEventListener('pointermove', move);
      document.removeEventListener('pointerup', up);
      document.removeEventListener('pointercancel', end);
      document.removeEventListener('keydown', esc, true);
      document.body.classList.remove('cal-dragging');
      if (st && st.sel) st.sel.remove();
      st = null;
    };
    const move = (e) => {
      if (!st) return;
      if (!st.moved && Math.abs(e.clientY - st.y0) < 6) return;
      st.moved = true;
      st.cur = slotAt(st.col, e.clientY);
      document.body.classList.add('cal-dragging');
      paint();
    };
    const up = () => {
      const s = st;
      if (!s) return;
      const moved = s.moved;
      const lo = Math.min(s.start, s.cur), hi = Math.max(s.start, s.cur);
      const day = s.col.dataset.day;
      end();
      if (!moved) return;
      // The click that follows a drag must not also open the slot under the pointer.
      const swallow = (ev) => { ev.stopPropagation(); ev.preventDefault(); };
      window.addEventListener('click', swallow, { capture: true, once: true });
      setTimeout(() => window.removeEventListener('click', swallow, true), 0);
      ref.invokeMethodAsync('DragCreate', day, lo * 30, (hi + 1) * 30).catch(() => { });
    };
    const esc = (e) => { if (e.key === 'Escape' && st) { e.stopPropagation(); end(); } };
    const down = (e) => {
      if (e.button !== 0 || e.pointerType === 'touch') return; // touch keeps scrolling
      const col = e.target.closest && e.target.closest('.cal-day-col[data-drag="1"]');
      if (!col || e.target.closest('.cal-event')) return;
      const s = slotAt(col, e.clientY);
      st = { col, start: s, cur: s, moved: false, y0: e.clientY, sel: null };
      document.addEventListener('pointermove', move);
      document.addEventListener('pointerup', up);
      document.addEventListener('pointercancel', end); // the browser took the gesture (scroll, rotation): drop the selection
      document.addEventListener('keydown', esc, true);
    };
    // Roving tabindex: one slot is a tab stop (the one last focused); arrows move focus between slots and days.
    const focusin = (e) => {
      const t = e.target;
      if (!t.classList || !t.classList.contains('cal-slot')) return;
      el.querySelectorAll('.cal-slot[tabindex="0"]').forEach((o) => { if (o !== t) o.setAttribute('tabindex', '-1'); });
      t.setAttribute('tabindex', '0');
    };
    const nav = (e) => {
      const t = e.target;
      if (!t.classList || !t.classList.contains('cal-slot') || e.altKey || e.ctrlKey || e.metaKey) return;
      const col = t.parentElement;
      const inCol = col.querySelectorAll('.cal-slot');
      const idx = Array.prototype.indexOf.call(inCol, t);
      let next = null;
      if (e.key === 'ArrowDown') next = inCol[Math.min(idx + 1, inCol.length - 1)];
      else if (e.key === 'ArrowUp') next = inCol[Math.max(idx - 1, 0)];
      else if (e.key === 'Home') next = inCol[0];
      else if (e.key === 'End') next = inCol[inCol.length - 1];
      else if (e.key === 'ArrowRight' || e.key === 'ArrowLeft') {
        const cols = Array.from(el.querySelectorAll('.cal-day-col'));
        const target = cols[cols.indexOf(col) + (e.key === 'ArrowRight' ? 1 : -1)];
        if (!target) return; // past the first / last day: the page shifts the period
        next = target.querySelectorAll('.cal-slot')[idx];
      }
      if (!next) return;
      e.preventDefault();
      e.stopPropagation();
      next.focus();
      next.scrollIntoView({ block: 'nearest' });
    };
    el.addEventListener('pointerdown', down);
    el.addEventListener('focusin', focusin);
    el.addEventListener('keydown', nav);
    drags.set(id, { el, down, focusin, nav, cancel: end });
  };

  // ── Month cell height ──
  const months = new WeakMap();

  cal.observeMonthOff = function (el) {
    const ro = el && months.get(el);
    if (ro) ro.disconnect();
    if (el) months.delete(el);
  };

  cal.observeMonth = function (el, ref) {
    if (!el) return;
    cal.observeMonthOff(el);
    let raf = 0;
    const report = () => {
      const cell = el.querySelector('.cal-month-cell');
      if (cell) ref.invokeMethodAsync('CellHeight', cell.getBoundingClientRect().height).catch(() => { });
    };
    const ro = new ResizeObserver(() => { cancelAnimationFrame(raf); raf = requestAnimationFrame(report); });
    ro.observe(el);
    months.set(el, ro);
    requestAnimationFrame(report);
  };

  // ── Settings sheet: access ladder as a fixed popover that flips up when there is no room below ──
  cal.placeLadder = function () {
    const l = document.querySelector('.cs-sheet .cs-ladder');
    if (!l) return;
    if (window.matchMedia('(max-width: 760px)').matches) { l.dataset.placed = '1'; return; } // phones: bottom sheet via CSS
    const anchor = l.parentElement.querySelector('.cs-lvl.on') || l.parentElement;
    const place = () => {
      const a = anchor.getBoundingClientRect();
      const h = l.offsetHeight, w = l.offsetWidth;
      const below = window.innerHeight - a.bottom - 8, above = a.top - 8;
      let top = below >= h || below >= above ? a.bottom + 6 : a.top - h - 6;
      top = Math.max(8, Math.min(top, window.innerHeight - h - 8));
      const left = Math.max(8, Math.min(a.right - w, window.innerWidth - w - 8));
      l.style.top = top + 'px';
      l.style.left = left + 'px';
      l.dataset.placed = '1';
    };
    place();
    const body = l.closest('.cs-body');
    if (body && !l._followScroll) { l._followScroll = true; body.addEventListener('scroll', place, { passive: true }); }
  };

  // #110: the ICS feed address, shown once — select it so Ctrl+C works where the Clipboard API is unavailable.
  cal.selectText = function (id) {
    const el = document.getElementById(id);
    if (el && el.select) { el.focus(); el.select(); }
  };
})();
