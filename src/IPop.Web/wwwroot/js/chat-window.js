// Sliding-window coordinator and scroll-hover suppression for the chat message list.
// Pure helpers are exported at the bottom for tests/chat-window.test.cjs.
(function (root) {
  const DEFAULT_STEP = 16;
  const SCROLL_IDLE_MS = 180;
  const HOVER_INTENT_MS = 90;
  const FAST_JUMP_MARGIN = 480;

  function clamp01(v) {
    return v <= 0 ? 0 : v >= 1 ? 1 : v;
  }

  /** Estimate target index inside a skipped top/bottom spacer for fast scrollbar jumps. */
  function estimateTargetIndex(offsetPx, spanPx, count, offsetBase) {
    if (count <= 0) return offsetBase || 0;
    const ratio = clamp01(offsetPx / Math.max(1, spanPx));
    return (offsetBase || 0) + Math.min(count - 1, Math.floor(ratio * count));
  }

  /** Decide whether the current scroll viewport needs a window shift or jump (or nothing). */
  function computeWindowAction(s) {
    if (!s || s.total <= 0) return null;
    if (s.winStart > 0 && s.top < s.bandTop - FAST_JUMP_MARGIN) {
      return { kind: 'jump', targetIndex: estimateTargetIndex(s.top, s.bandTop, s.winStart, 0) };
    }
    if (s.winEnd < s.total && s.top + s.clientHeight > s.bandBottom + FAST_JUMP_MARGIN) {
      const span = Math.max(1, s.scrollHeight - s.bandBottom);
      const pos = s.top + s.clientHeight * 0.5 - s.bandBottom;
      return { kind: 'jump', targetIndex: estimateTargetIndex(pos, span, s.total - s.winEnd, s.winEnd) };
    }
    if (s.winStart > 0 && s.top <= s.triggerUpY) return { kind: 'shift', dir: -1, step: DEFAULT_STEP };
    if (s.winEnd < s.total && s.top + s.clientHeight >= s.triggerDownY) return { kind: 'shift', dir: 1, step: DEFAULT_STEP };
    return null;
  }

  /** The list got shorter while the reader was at the newest message (gap = px below the view before that). */
  function keepsNewest(gap, was, now) {
    return now < was && gap < 80;
  }

  if (typeof module === 'object' && module.exports) {
    module.exports = { computeWindowAction, keepsNewest, estimateTargetIndex, DEFAULT_STEP };
  }
  if (!root || !root.document) return;

  const ipop = root.ipop = root.ipop || {};

  function visibleRows(list) {
    return Array.from(list.querySelectorAll(':scope > .msg[data-msg-id]'));
  }

  function pickAnchor(rows, dir, scrollTop, step) {
    if (!rows.length) return null;
    const shift = step || DEFAULT_STEP;
    const lo = dir > 0 ? Math.min(rows.length - 1, shift) : 0;
    const hi = dir < 0 ? Math.max(0, rows.length - 1 - shift) : rows.length - 1;
    let chosen = rows[dir < 0 ? hi : lo];
    for (let i = lo; i <= hi; i++) {
      const r = rows[i];
      if (r.offsetTop + r.offsetHeight >= scrollTop) {
        chosen = r;
        break;
      }
    }
    const id = chosen && chosen.getAttribute('data-msg-id');
    return id ? { id, offsetTop: chosen.offsetTop } : null;
  }

  function measureState(list, s) {
    s.dirty = false;
    s.clientH = list.clientHeight;
    s.scrollH = list.scrollHeight;
    const rows = visibleRows(list);
    if (!rows.length) {
      s.bandTop = 0;
      s.bandBottom = s.scrollH;
      s.triggerUpY = -1;
      s.triggerDownY = s.scrollH + 1;
      return;
    }
    let sum = 0;
    for (const r of rows) {
      const id = r.getAttribute('data-msg-id');
      const h = r.offsetHeight;
      if (id && h > 0) s.heights.set(id, h);
      sum += h;
    }
    if (s.heights.size > 0) {
      let totalH = 0;
      for (const h of s.heights.values()) totalH += h;
      s.estAvg = Math.max(36, Math.min(480, Math.round(totalH / s.heights.size)));
    } else if (sum > 0) {
      s.estAvg = Math.max(36, Math.round(sum / rows.length));
    }
    const first = rows[0];
    const last = rows[rows.length - 1];
    s.bandTop = first.offsetTop;
    s.bandBottom = last.offsetTop + last.offsetHeight;
    const upIdx = Math.min(rows.length - 1, 20);
    const downIdx = Math.max(0, rows.length - 21);
    s.triggerUpY = rows[upIdx].offsetTop;
    s.triggerDownY = rows[downIdx].offsetTop;
    s.rows = rows;
  }

  function clearScrolling(s) {
    if (!s.scrolling) return;
    s.scrolling = false;
    clearTimeout(s.idleTimer);
    s.idleTimer = 0;
  }

  ipop.chatWindow = {
    bind(list, dotNet, winStart, winEnd, total, startDayLabel) {
      if (!list || !dotNet) return;
      if (list._cw) this.unbind(list);
      const s = list._cw = {
        dotNet,
        winStart: winStart || 0,
        winEnd: winEnd || 0,
        total: total || 0,
        inFlight: false,
        pendingAnchor: null,
        heights: new Map(),
        estAvg: 80,
        dirty: true,
        bandTop: 0,
        bandBottom: 0,
        triggerUpY: -1,
        triggerDownY: 999999,
        clientH: 0,
        scrollH: 0,
        rows: [],
        scrolling: false,
        idleTimer: 0,
        raf: 0,
        lastWheelPx: null,
      };
      list.dataset.winStart = String(s.winStart);
      if (startDayLabel) list.dataset.startDay = startDayLabel;
      else delete list.dataset.startDay;

      const evaluate = () => {
        s.raf = 0;
        if (s.inFlight || s.total <= 0) return;
        if (s.suppressUntil && Date.now() < s.suppressUntil) return;
        if (s.winStart === 0 && s.winEnd >= s.total) return;
        if (s.dirty) measureState(list, s);
        const action = computeWindowAction({
          top: list.scrollTop,
          clientHeight: s.clientH,
          scrollHeight: s.scrollH,
          winStart: s.winStart,
          winEnd: s.winEnd,
          total: s.total,
          bandTop: s.bandTop,
          bandBottom: s.bandBottom,
          triggerUpY: s.triggerUpY,
          triggerDownY: s.triggerDownY,
        });
        if (!action) return;
        s.inFlight = true;
        if (action.kind === 'shift') {
          s.pendingAnchor = pickAnchor(s.rows, action.dir, list.scrollTop, action.step);
          dotNet.invokeMethodAsync('OnWindowShift', action.dir, s.estAvg).catch(() => { s.inFlight = false; });
        } else {
          s.pendingAnchor = null;
          dotNet.invokeMethodAsync('OnWindowJump', action.targetIndex, s.estAvg).catch(() => { s.inFlight = false; });
        }
      };

      s.onScroll = () => {
        s.scrolling = true;
        clearTimeout(s.hoverTimer);
        clearTimeout(s.idleTimer);
        s.idleTimer = setTimeout(() => clearScrolling(s), SCROLL_IDLE_MS);
        if (!s.raf) s.raf = root.requestAnimationFrame(evaluate);
      };
      s.onWheel = () => {
        s.scrolling = true;
        clearTimeout(s.hoverTimer);
        clearTimeout(s.idleTimer);
        s.idleTimer = setTimeout(() => clearScrolling(s), SCROLL_IDLE_MS);
      };
      s.onPointerDown = () => clearScrolling(s);
      s.onPointerMove = (e) => {
        if (!s.scrolling) return;
        const prev = s.lastWheelPx;
        s.lastWheelPx = { x: e.clientX, y: e.clientY };
        if (prev && (Math.abs(e.clientX - prev.x) > 5 || Math.abs(e.clientY - prev.y) > 5)) {
          clearScrolling(s);
        }
      };
      s.onMouseLeave = () => clearTimeout(s.hoverTimer);
      s.onMouseOver = (e) => {
        if (s.scrolling) return;
        const row = e.target && e.target.closest ? e.target.closest('.msg[data-msg-id]') : null;
        const id = row && row.getAttribute('data-msg-id');
        if (!id || id === s.lastHoverId) return;
        clearTimeout(s.hoverTimer);
        s.hoverTimer = setTimeout(() => {
          if (s.scrolling) return;
          s.lastHoverId = id;
          dotNet.invokeMethodAsync('OnHoverMsg', id).catch(() => {});
        }, HOVER_INTENT_MS);
      };

      list.addEventListener('scroll', s.onScroll, { passive: true });
      list.addEventListener('wheel', s.onWheel, { passive: true });
      list.addEventListener('pointerdown', s.onPointerDown, { passive: true });
      list.addEventListener('pointermove', s.onPointerMove, { passive: true });
      list.addEventListener('mouseleave', s.onMouseLeave, { passive: true });
      list.addEventListener('mouseover', s.onMouseOver, { passive: true });

      if (typeof root.MutationObserver === 'function') {
        s.mo = new root.MutationObserver(() => {
          if (s.pendingAnchor) {
            const el = list.querySelector(':scope > .msg[data-msg-id="' + s.pendingAnchor.id + '"]');
            if (el) {
              const delta = el.offsetTop - s.pendingAnchor.offsetTop;
              if (delta !== 0) list.scrollTop += delta;
            }
            s.pendingAnchor = null;
          }
          s.dirty = true;
        });
        s.mo.observe(list, { childList: true });
      }
      if (typeof root.ResizeObserver === 'function') {
        let lastW = list.clientWidth || 0;
        let lastH = list.clientHeight || 0;
        s.ro = new root.ResizeObserver(() => {
          const w = list.clientWidth || 0;
          const h = list.clientHeight || 0;
          if (w !== lastW || h !== lastH) {
            // Phone keyboard: the list got shorter. A reader at the newest message stays there.
            const gap = list.scrollHeight - list.scrollTop - lastH;
            if (keepsNewest(gap, lastH, h) && ipop.mobile && ipop.mobile.isMobile()) list.scrollTop = list.scrollHeight;
            lastW = w;
            lastH = h;
            s.dirty = true;
          }
        });
        s.ro.observe(list);
      }
      s.evaluate = evaluate;
      // Calibrate average row height once windowed so the first scroll frame never stalls reading 140 offsetHeights.
      if (s.total > 0 && !(s.winStart === 0 && s.winEnd >= s.total) && typeof root.requestAnimationFrame === 'function') {
        root.requestAnimationFrame(() => {
          if (!list._cw) return;
          measureState(list, s);
          if (s.estAvg > 0) dotNet.invokeMethodAsync('SetAvgHeight', s.estAvg).catch(() => {});
        });
      }
    },

    update(list, winStart, winEnd, total, startDayLabel, suppressAutoShift) {
      const s = list && list._cw;
      if (!s) return;
      const ws = winStart || 0, we = winEnd || 0, tot = total || 0, day = startDayLabel || null;
      if (suppressAutoShift) s.suppressUntil = Date.now() + 1200;
      if (s.winStart === ws && s.winEnd === we && s.total === tot && (list.dataset.startDay || null) === day) {
        s.inFlight = false;
        return;
      }
      s.winStart = ws;
      s.winEnd = we;
      s.total = tot;
      s.inFlight = false;
      s.dirty = true;
      list.dataset.winStart = String(s.winStart);
      if (day) list.dataset.startDay = day;
      else delete list.dataset.startDay;
      ipop.chatDatePill?.invalidate?.(list);
      if (!s.raf) s.raf = root.requestAnimationFrame(s.evaluate);
    },

    captureAnchor(list) {
      const s = list && list._cw;
      if (!s) return false;
      const rows = visibleRows(list);
      const top = list.scrollTop;
      const target = rows.find(r => r.offsetTop + r.offsetHeight >= top + 4) || rows[0];
      if (!target) return false;
      const id = target.getAttribute('data-msg-id');
      if (!id) return false;
      s.pendingAnchor = { id, offsetTop: target.offsetTop };
      return true;
    },

    unbind(list) {
      const s = list && list._cw;
      if (!s) return;
      list.removeEventListener('scroll', s.onScroll);
      list.removeEventListener('wheel', s.onWheel);
      list.removeEventListener('pointerdown', s.onPointerDown);
      list.removeEventListener('pointermove', s.onPointerMove);
      list.removeEventListener('mouseleave', s.onMouseLeave);
      list.removeEventListener('mouseover', s.onMouseOver);
      if (s.mo) s.mo.disconnect();
      if (s.ro) s.ro.disconnect();
      clearTimeout(s.hoverTimer);
      clearTimeout(s.idleTimer);
      if (s.raf && typeof root.cancelAnimationFrame === 'function') root.cancelAnimationFrame(s.raf);
      delete list.dataset.winStart;
      delete list.dataset.startDay;
      delete list._cw;
    },
  };
})(typeof window !== 'undefined' ? window : null);
