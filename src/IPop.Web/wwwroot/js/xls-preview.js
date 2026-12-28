// Spreadsheet previews (.xls / .xlsx / .csv) drawn with SheetJS (lib/sheetjs, loaded on demand by lazy.js).
//   ipop.renderOffice(b64|url, ext) Files Quick Look (#office-preview)
//   ipop.renderXls(hostId, blobUrl) chat/mail AttachmentViewer
// Everything that comes from the workbook (sheet names, cell text, link targets) reaches the page as
// text nodes or checked attributes, never as HTML: a sheet named <img src=x onerror=…> used to run
// script in the iPop origin (audit item 62, B-1). Pure helpers are exported for Node unit tests.
(function (root) {
  'use strict';

  const MAX_ROWS = 5000;
  const MAX_COLS = 256;
  const SAFE_LINK = /^(https?:|mailto:)/i;

  /** Only web and mail links survive; javascript:, data:, file: and the like are dropped. */
  function safeHref(target) {
    const t = String(target == null ? '' : target).trim();
    return SAFE_LINK.test(t) ? t : null;
  }

  /** The text Excel shows for a cell (formatted value first, raw value as fallback). */
  function cellText(cell) {
    if (!cell) return '';
    if (cell.w != null) return String(cell.w);
    return cell.v == null ? '' : String(cell.v);
  }

  /** Builds a <table> for one sheet with createElement/textContent only. */
  function buildTable(doc, X, ws) {
    const table = doc.createElement('table');
    table.style.width = '100%';
    table.style.borderCollapse = 'collapse';
    table.style.fontSize = '12px';
    const body = doc.createElement('tbody');
    table.appendChild(body);
    if (!ws || !ws['!ref']) return { table, clipped: false };

    const range = X.utils.decode_range(ws['!ref']);
    const lastRow = Math.min(range.e.r, range.s.r + MAX_ROWS - 1);
    const lastCol = Math.min(range.e.c, range.s.c + MAX_COLS - 1);
    const spans = new Map();
    const covered = new Set();
    for (const m of ws['!merges'] || []) {
      spans.set(m.s.r + ',' + m.s.c, { rows: m.e.r - m.s.r + 1, cols: m.e.c - m.s.c + 1 });
      for (let r = m.s.r; r <= m.e.r; r++)
        for (let c = m.s.c; c <= m.e.c; c++)
          if (r !== m.s.r || c !== m.s.c) covered.add(r + ',' + c);
    }

    for (let r = range.s.r; r <= lastRow; r++) {
      const tr = doc.createElement('tr');
      for (let c = range.s.c; c <= lastCol; c++) {
        const key = r + ',' + c;
        if (covered.has(key)) continue;
        const td = doc.createElement('td');
        td.style.border = '1px solid var(--line-soft)';
        td.style.padding = '6px 8px';
        const span = spans.get(key);
        if (span && span.rows > 1) td.setAttribute('rowspan', String(span.rows));
        if (span && span.cols > 1) td.setAttribute('colspan', String(span.cols));
        const cell = ws[X.utils.encode_cell({ r, c })];
        const text = cellText(cell);
        const href = cell && cell.l ? safeHref(cell.l.Target) : null;
        if (href) {
          const a = doc.createElement('a');
          a.setAttribute('href', href);
          a.setAttribute('target', '_blank');
          a.setAttribute('rel', 'noopener noreferrer');
          a.textContent = text;
          td.appendChild(a);
        } else {
          td.textContent = text;
        }
        tr.appendChild(td);
      }
      body.appendChild(tr);
    }
    return { table, clipped: lastRow < range.e.r || lastCol < range.e.c };
  }

  // Active tab mirrors the app's .nav-item.active pattern: soft accent fill + accent-ink text.
  const tabCss = on => (on
    ? 'border:1px solid rgba(46,125,91,0.3); background:var(--accent-soft); color:var(--accent-ink)'
    : 'border:1px solid var(--line); background:var(--surface); color:var(--ink)')
    + '; padding:4px 10px; border-radius:7px; cursor:pointer; font-size:11px; font-weight:600';

  /**
   * Draws sheet tabs + the first sheet into host. variant "files" uses inline styles (Quick Look),
   * "attachment" uses the AttachmentViewer classes (.xls-tabs / .xls-tab.on / .xls-sheet).
   */
  function renderWorkbook(doc, X, wb, host, variant) {
    const files = variant === 'files';
    const bar = doc.createElement('div');
    const view = doc.createElement('div');
    if (files) {
      bar.style.cssText = 'display:flex; flex-wrap:wrap; gap:4px; margin-bottom:8px; padding:4px 2px; border-bottom:1px solid var(--line-soft)';
      view.style.cssText = 'overflow:auto; max-height:calc(100dvh - 230px); border:1px solid var(--line-soft); border-radius:12px; background:var(--surface); padding:12px';
    } else {
      bar.className = 'xls-tabs';
      view.className = 'xls-sheet';
    }

    const buttons = [];
    const show = index => {
      buttons.forEach((b, i) => {
        if (files) b.style.cssText = tabCss(i === index);
        else b.classList.toggle('on', i === index);
      });
      const { table, clipped } = buildTable(doc, X, wb.Sheets[wb.SheetNames[index]]);
      view.replaceChildren(table);
      if (clipped) {
        const note = doc.createElement('p');
        note.textContent = 'Showing the first ' + MAX_ROWS + ' rows and ' + MAX_COLS + ' columns. Download the file to see all of it.';
        view.appendChild(note);
      }
    };
    wb.SheetNames.forEach((name, i) => {
      const b = doc.createElement('button');
      b.setAttribute('type', 'button');
      if (!files) b.className = 'xls-tab';
      b.textContent = name;
      b.addEventListener('click', () => show(i));
      buttons.push(b);
      bar.appendChild(b);
    });
    host.replaceChildren(bar, view);
    if (wb.SheetNames.length) show(0);
  }

  function failNote(doc, host) {
    const box = doc.createElement('div');
    box.className = 'note err';
    const span = doc.createElement('span');
    span.textContent = 'Preview failed - use Download.';
    box.appendChild(span);
    host.replaceChildren(box);
  }

  // `source` is base64 (older callers) or an absolute https?:// URL: Files passes a signed /api/files/get/... URL so the
  // workbook is fetched by the browser and never travels through the WASM heap as base64 (audit item 62, B-6).
  // A URL makes this return a Promise<boolean>; base64 stays synchronous.
  function renderOffice(source, ext) {
    const doc = root.document;
    const host = doc.getElementById('office-preview');
    if (!host) return false;
    if (ext !== 'xlsx' && ext !== 'xls' && ext !== 'csv') return false;
    if (!root.XLSX) return false;
    const draw = bin => renderWorkbook(doc, root.XLSX, root.XLSX.read(bin, { type: 'array' }), host, 'files');
    if (/^https?:\/\//i.test(source)) {
      return fetch(source)
        .then(res => { if (!res.ok) throw new Error('HTTP ' + res.status); return res.arrayBuffer(); })
        .then(buf => { draw(new Uint8Array(buf)); return true; })
        .catch(() => { failNote(doc, host); return true; });
    }
    try { draw(Uint8Array.from(atob(source), c => c.charCodeAt(0))); } catch { failNote(doc, host); }
    return true;
  }

  async function renderXls(hostId, blobUrl) {
    const doc = root.document;
    const host = doc.getElementById(hostId);
    if (!host || !blobUrl) return 'no-host';
    try {
      if (!root.XLSX) return 'no-lib';
      const buf = await (await fetch(blobUrl)).arrayBuffer();
      renderWorkbook(doc, root.XLSX, root.XLSX.read(new Uint8Array(buf), { type: 'array' }), host, 'attachment');
      return 'ok';
    } catch (e) {
      return 'error:' + (e && e.message ? e.message : 'unknown');
    }
  }

  const api = { safeHref, cellText, buildTable, renderWorkbook, renderOffice, renderXls };
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  if (root && root.ipop) Object.assign(root.ipop, { renderOffice, renderXls });
})(typeof window !== 'undefined' ? window : globalThis);
