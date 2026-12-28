/* Projects Table columns (theme B1): resize a column by its right edge and move it by the grip in its heading.
   Both are pointer drags on the .pv2-root element; pointer moves only touch the DOM (a CSS variable for the width,
   a marker class for the drop place) and .NET is called once when the drag ends, so the table never re-renders
   while the mouse moves. Called from ProjectTableView: ipopCols.init(root, dotNetRef) / ipopCols.off(root). */
(function () {
  if (window.ipopCols) return;
  const MIN = 60, MAX = 600, THRESHOLD = 5;
  const state = new WeakMap();

  function init(root, dotNet) {
    if (!root) return;
    const old = state.get(root);
    if (old) old.off();
    let rz = null, dr = null;

    const heads = row => Array.from(row.querySelectorAll(':scope > .pv2-hc[data-col]'));
    const mark = (key, cls) => root.querySelectorAll('.pv2-hc[data-col="' + key + '"]').forEach(c => c.classList.add(cls));
    const clearMarks = () => root.querySelectorAll('.pv2-drop-before, .pv2-drop-after, .pv2-col-moving')
      .forEach(c => c.classList.remove('pv2-drop-before', 'pv2-drop-after', 'pv2-col-moving'));

    const down = e => {
      if (e.button !== 0 || !e.target.closest) return;
      const h = e.target.closest('.plist-col-resize[data-col]');
      if (h && root.contains(h)) {
        const head = h.closest('.pv2-hc');
        rz = { h, key: h.dataset.col, x0: e.clientX, w0: Math.round(head ? head.getBoundingClientRect().width : 140), w: null };
        try { h.setPointerCapture(e.pointerId); } catch (_) { }
        root.classList.add('is-resizing');
        e.preventDefault();
        return;
      }
      const g = e.target.closest('.pv2-col-grip[data-col]');
      if (g && root.contains(g)) {
        const row = g.closest('.pv2-head');
        dr = { g, key: g.dataset.col, row, x0: e.clientX, started: false, target: null, after: false, ghost: null };
        try { g.setPointerCapture(e.pointerId); } catch (_) { }
        e.preventDefault();
      }
    };

    const startDrag = e => {
      dr.started = true;
      root.classList.add('is-colmoving');
      mark(dr.key, 'pv2-col-moving');
      const label = dr.g.parentElement.querySelector('.nm');
      const ghost = document.createElement('div');
      ghost.className = 'pv2-col-ghost';
      ghost.textContent = label ? label.textContent : '';
      document.body.appendChild(ghost);
      dr.ghost = ghost;
    };

    const over = e => {
      const all = heads(dr.row);
      let target = null, after = false;
      for (const c of all) {
        const r = c.getBoundingClientRect();
        if (e.clientX >= r.left && e.clientX <= r.right) { target = c; after = e.clientX > r.left + r.width / 2; break; }
      }
      // Nothing goes in front of Task, and a column cannot be dropped on itself.
      if (target && target.dataset.col === 'task') after = true;
      if (target && target.dataset.col === dr.key) target = null;
      root.querySelectorAll('.pv2-drop-before, .pv2-drop-after').forEach(c => c.classList.remove('pv2-drop-before', 'pv2-drop-after'));
      dr.target = target ? target.dataset.col : null;
      dr.after = after;
      if (target) mark(dr.target, after ? 'pv2-drop-after' : 'pv2-drop-before');
      // Scroll sideways when the pointer nears an edge of the table.
      const sc = dr.row.closest('.pv2-tbl');
      if (sc) {
        const b = sc.getBoundingClientRect();
        if (e.clientX > b.right - 40) sc.scrollLeft += 14;
        else if (e.clientX < b.left + 40) sc.scrollLeft -= 14;
      }
    };

    const move = e => {
      if (rz) {
        const w = Math.max(MIN, Math.min(MAX, Math.round(rz.w0 + e.clientX - rz.x0)));
        if (w === rz.w) return;
        rz.w = w;
        root.style.setProperty('--pv2cw-' + rz.key, w + 'px');
        return;
      }
      if (!dr) return;
      if (!dr.started) {
        if (Math.abs(e.clientX - dr.x0) < THRESHOLD) return;
        startDrag(e);
      }
      dr.ghost.style.transform = 'translate(' + (e.clientX + 12) + 'px,' + (e.clientY + 12) + 'px)';
      over(e);
    };

    const up = e => {
      if (rz) {
        const x = rz; rz = null;
        try { x.h.releasePointerCapture(e.pointerId); } catch (_) { }
        root.classList.remove('is-resizing');
        if (x.w == null || e.type === 'pointercancel') { root.style.removeProperty('--pv2cw-' + x.key); return; }
        // Keep the dragged width until .NET has rendered it inline, then drop the override.
        dotNet.invokeMethodAsync('ColumnResized', x.key, x.w)
          .catch(() => { }).finally(() => root.style.removeProperty('--pv2cw-' + x.key));
        return;
      }
      if (!dr) return;
      const x = dr; dr = null;
      try { x.g.releasePointerCapture(e.pointerId); } catch (_) { }
      if (x.ghost) x.ghost.remove();
      root.classList.remove('is-colmoving');
      clearMarks();
      if (x.started && x.target && e.type !== 'pointercancel')
        dotNet.invokeMethodAsync('ColumnMoved', x.key, x.target, x.after).catch(() => { });
    };

    // Every group has its own scrolling table: keep them side by side (one scroll position for the whole Table), and
    // give a table that appears later (a folded group opened, a refresh) the position the others have.
    // The pinned Task cell gets a soft edge while columns slide under it (scroll does not bubble: capture).
    let left = 0;
    const tables = () => Array.from(root.querySelectorAll('.pv2-tbl'));
    const scrolled = e => {
      const t = e.target;
      if (!t || !t.classList || !t.classList.contains('pv2-tbl')) return;
      left = t.scrollLeft;
      for (const o of tables()) {
        if (o !== t && Math.abs(o.scrollLeft - left) > 1) o.scrollLeft = left;
        o.classList.toggle('pv2-scrolled', left > 0);
      }
    };
    const adopt = () => {
      if (!left) return;
      for (const o of tables()) { if (Math.abs(o.scrollLeft - left) > 1) o.scrollLeft = left; o.classList.add('pv2-scrolled'); }
    };
    const watcher = new MutationObserver(adopt);
    watcher.observe(root, { childList: true, subtree: true });

    root.addEventListener('scroll', scrolled, true);
    root.addEventListener('pointerdown', down);
    root.addEventListener('pointermove', move);
    root.addEventListener('pointerup', up);
    root.addEventListener('pointercancel', up);
    state.set(root, {
      off() {
        watcher.disconnect();
        root.removeEventListener('scroll', scrolled, true);
        root.removeEventListener('pointerdown', down); root.removeEventListener('pointermove', move);
        root.removeEventListener('pointerup', up); root.removeEventListener('pointercancel', up);
        state.delete(root);
      },
    });
  }

  window.ipopCols = { init, off(root) { const s = root && state.get(root); if (s) s.off(); } };
})();
