// Excel lets left-aligned, non-wrapped text spill into empty cells to its right; Radzen clips every cell at its
// own edge ("Divisi and-or D", "Emplo", Files audit item 62 P-5). ipop.excelOverflow.attach(host) watches the
// preview grid and lets such text run over the empty neighbours, stopping at the first cell that has content.
// Wrapped cells are clipped by CSS (css/v6/excel-preview.css, P-6). Pure planning code is exported for Node tests.
(function (root) {
  'use strict';

  /**
   * Which cells may spill, and how far (px beyond their own width).
   * cells: [{ row, left, width, text, nowrap, align, textWidth }]  (all rendered cells, empties included)
   * horizon: right edge of the last rendered column; a neighbour we cannot see is never assumed empty.
   * Returns Map(cell -> extraPx).
   */
  function planSpill(cells, horizon) {
    const byRow = new Map();
    for (const c of cells) {
      if (!byRow.has(c.row)) byRow.set(c.row, []);
      byRow.get(c.row).push(c);
    }
    const plan = new Map();
    for (const row of byRow.values()) {
      row.sort((a, b) => a.left - b.left);
      row.forEach((c, i) => {
        if (!c.nowrap || !c.text.trim() || (c.align && c.align !== 'left')) return;
        if (c.textWidth <= c.width + 1) return;
        let limit = horizon;
        for (let j = i + 1; j < row.length; j++) {
          if (row[j].left < c.left + c.width - 1) continue;
          if (row[j].text.trim()) { limit = row[j].left; break; }
        }
        const room = limit - c.left;
        if (room <= c.width + 1) return;
        plan.set(c, Math.min(c.textWidth, room) - c.width);
      });
    }
    return plan;
  }

  /** 'left' | 'center' | 'right' from the inline style Radzen writes (flex cells use justify-content). */
  function alignOf(style) {
    const j = style.justifyContent, t = style.textAlign;
    if (j === 'center' || t === 'center') return 'center';
    if (j === 'flex-end' || j === 'end' || t === 'right' || t === 'end') return 'right';
    return 'left';
  }

  function measure(host) {
    const els = Array.from(host.querySelectorAll('.rz-spreadsheet-cell'));
    const cells = els.map((el) => ({
      el,
      row: el.dataset.row,
      left: parseFloat(el.style.insetInlineStart) || 0,
      width: parseFloat(el.style.width) || 0,
      text: el.textContent || '',
      nowrap: el.style.whiteSpace === 'nowrap',
      align: alignOf(el.style),
      textWidth: el.scrollWidth,
    }));
    const horizon = cells.reduce((m, c) => Math.max(m, c.left + c.width), 0);
    return { cells, horizon };
  }

  function apply(host) {
    const { cells, horizon } = measure(host);
    for (const [c, extra] of planSpill(cells.filter((x) => !x.el.dataset.spill), horizon)) {
      c.el.dataset.spill = '1';
      c.el.style.overflow = 'visible';
      c.el.style.zIndex = '1';
      c.el.style.clipPath = 'inset(0 ' + (-extra) + 'px 0 0)';
    }
  }

  const hosts = new WeakSet();
  function attach(host) {
    if (!host || hosts.has(host) || typeof MutationObserver === 'undefined') return;
    hosts.add(host);
    let queued = false;
    const run = () => {
      queued = false;
      if (!host.isConnected) { obs.disconnect(); return; }
      apply(host);
    };
    // Only child additions: our own style edits must not retrigger the pass.
    const obs = new MutationObserver(() => { if (!queued) { queued = true; requestAnimationFrame(run); } });
    obs.observe(host, { childList: true, subtree: true });
    requestAnimationFrame(run);
  }

  const api = { planSpill, alignOf, attach };
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  if (root && root.ipop) root.ipop.excelOverflow = api;
})(typeof window !== 'undefined' ? window : globalThis);
