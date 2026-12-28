// Mail: size of the docked New Message window, remembered per device (localStorage). The handle sits in the top-left
// corner (the window is anchored bottom-right, so dragging up/left grows it); a badge shows "W × H" while it is used,
// with "Reset size". The size goes into the CSS variables --mcw-w / --mcw-h that mail-compose-window.css reads; the phone
// keeps its full screen (the variables are only applied outside the phone query, and the handle is hidden there).
window.ipopMailWindow = (() => {
  const KEY = "ipop.mail.windowSize.v1";
  const MIN_W = 560, MIN_H = 420, DEFAULT_W = 880, DEFAULT_H = 640;
  const SIDE = 48, TOP = 96;           // what the CSS leaves free around the window: calc(100vw - 48px), calc(100vh - 96px)
  const STEP = 24;
  // The one phone breakpoint of the app (js/mobile.js); the width check is only the fallback when that script is missing.
  const phone = () => (window.ipop && ipop.mobile ? matchMedia(ipop.mobile.PHONE_QUERY).matches : innerWidth < 768);
  const maxW = () => Math.max(MIN_W, innerWidth - SIDE);
  const maxH = () => Math.max(MIN_H, innerHeight - TOP);
  const clamp = (v, lo, hi) => Math.min(hi, Math.max(lo, Math.round(v)));

  function load() {
    try {
      const v = JSON.parse(localStorage.getItem(KEY) || "null");
      if (v && Number.isFinite(v.w) && Number.isFinite(v.h)) return { w: v.w, h: v.h };
    } catch { /* private mode or damaged value: use the default size */ }
    return null;
  }
  function save(size) { try { localStorage.setItem(KEY, JSON.stringify(size)); } catch { /* not remembered, still works */ } }
  function forget() { try { localStorage.removeItem(KEY); } catch { /* nothing to forget */ } }

  const apply = (el, size) => {
    if (!size) { el.style.removeProperty("--mcw-w"); el.style.removeProperty("--mcw-h"); return; }
    el.style.setProperty("--mcw-w", clamp(size.w, MIN_W, maxW()) + "px");
    el.style.setProperty("--mcw-h", clamp(size.h, MIN_H, maxH()) + "px");
  };
  const current = el => { const r = el.getBoundingClientRect(); return { w: Math.round(r.width), h: Math.round(r.height) }; };

  function showBadge(el, text, keep) {
    const badge = el.querySelector(".mcw-badge");
    if (!badge) return;
    badge.querySelector(".mcw-size").textContent = text;
    badge.hidden = false;
    clearTimeout(badge._hide);
    if (!keep) badge._hide = setTimeout(() => { if (!el.classList.contains("mcw-resizing") && !badge.matches(":hover") && !badge.contains(document.activeElement)) badge.hidden = true; }, 2500);
  }
  const sizeText = (el, remembered) => { const s = current(el); return `${s.w} × ${s.h}` + (remembered ? " · size is remembered on this device" : ""); };

  function bind(el) {
    if (typeof el === "string") el = document.querySelector(el);
    if (!el) return;
    if (el._ipopWin) { if (!phone()) apply(el, load()); return; }
    const st = { startX: 0, startY: 0, startW: 0, startH: 0, id: null };

    const onDown = e => {
      const h = e.target.closest && e.target.closest(".mcw-rsz");
      if (!h || !el.contains(h) || phone() || e.button > 0) return;
      e.preventDefault();
      const s = current(el);
      Object.assign(st, { startX: e.clientX, startY: e.clientY, startW: s.w, startH: s.h, id: e.pointerId });
      try { h.setPointerCapture(e.pointerId); } catch { /* the move listener below is on the window anyway */ }
      el.classList.add("mcw-resizing");
      showBadge(el, sizeText(el, false), true);
    };
    const onMove = e => {
      if (st.id !== e.pointerId) return;
      apply(el, { w: st.startW + (st.startX - e.clientX), h: st.startH + (st.startY - e.clientY) });
      showBadge(el, sizeText(el, false), true);
    };
    const onUp = e => {
      if (st.id !== e.pointerId) return;
      st.id = null;
      el.classList.remove("mcw-resizing");
      const s = current(el);
      save(s);
      showBadge(el, sizeText(el, true), false);
    };
    const onKey = e => {
      const h = e.target.closest && e.target.closest(".mcw-rsz");
      if (!h || phone()) return;
      const k = e.key, big = e.shiftKey ? 4 : 1;
      const d = { ArrowLeft: [STEP, 0], ArrowRight: [-STEP, 0], ArrowUp: [0, STEP], ArrowDown: [0, -STEP] }[k];
      if (!d) return;
      e.preventDefault();
      const s = current(el);
      const next = { w: s.w + d[0] * big, h: s.h + d[1] * big };
      apply(el, next);
      save(current(el));
      showBadge(el, sizeText(el, true), false);
    };
    const onClick = e => {
      const b = e.target.closest && e.target.closest(".mcw-reset");
      if (!b || !el.contains(b)) return;
      e.preventDefault();
      forget();
      apply(el, null);
      // The size is back to the CSS default after the next layout.
      requestAnimationFrame(() => showBadge(el, sizeText(el, false) + " · default size", false));
    };
    const onFocus = () => showBadge(el, sizeText(el, !!load()), true);
    const onBlur = e => { if (!el.contains(e.relatedTarget)) showBadge(el, sizeText(el, !!load()), false); };
    const onHover = e => { if (e.target.closest && e.target.closest(".mcw-rsz-wrap")) showBadge(el, sizeText(el, !!load()), true); };
    const onLeave = e => { if (e.target.closest && e.target.closest(".mcw-rsz-wrap")) showBadge(el, sizeText(el, !!load()), false); };
    const onWindow = () => { if (!phone()) { apply(el, load()); } };

    el.addEventListener("pointerdown", onDown);
    window.addEventListener("pointermove", onMove);
    window.addEventListener("pointerup", onUp);
    window.addEventListener("pointercancel", onUp);
    el.addEventListener("keydown", onKey);
    el.addEventListener("click", onClick);
    const onFocusIn = e => { if (e.target.closest && e.target.closest(".mcw-rsz")) onFocus(); };
    const onFocusOut = e => { if (e.target.closest && e.target.closest(".mcw-rsz")) onBlur(e); };
    el.addEventListener("focusin", onFocusIn);
    el.addEventListener("focusout", onFocusOut);
    el.addEventListener("pointerover", onHover);
    el.addEventListener("pointerout", onLeave);
    window.addEventListener("resize", onWindow);
    el._ipopWin = { onDown, onMove, onUp, onKey, onClick, onWindow, onFocusIn, onFocusOut, onHover, onLeave };
    if (!phone()) apply(el, load());
  }

  function unbind(el) {
    if (typeof el === "string") el = document.querySelector(el);
    if (!el || !el._ipopWin) return;
    const h = el._ipopWin;
    el.removeEventListener("pointerdown", h.onDown);
    window.removeEventListener("pointermove", h.onMove);
    window.removeEventListener("pointerup", h.onUp);
    window.removeEventListener("pointercancel", h.onUp);
    el.removeEventListener("keydown", h.onKey);
    el.removeEventListener("click", h.onClick);
    el.removeEventListener("focusin", h.onFocusIn);
    el.removeEventListener("focusout", h.onFocusOut);
    el.removeEventListener("pointerover", h.onHover);
    el.removeEventListener("pointerout", h.onLeave);
    window.removeEventListener("resize", h.onWindow);
    delete el._ipopWin;
  }

  // A popover that must not be clipped by a scrolling row: fixed, right edge on the button's right edge, under it
  // (above when there is no room). Coordinates are corrected for a transformed ancestor (the maximised window).
  function placeBelow(btn, pop) {
    if (!btn || !pop) return;
    pop.style.position = "fixed";
    pop.style.left = "0px"; pop.style.top = "0px";
    const origin = pop.getBoundingClientRect();
    const b = btn.getBoundingClientRect();
    const w = pop.offsetWidth, h = pop.offsetHeight;
    let left = b.right - w, top = b.bottom + 6;
    if (top + h > innerHeight - 8 && b.top - 6 - h > 8) top = b.top - 6 - h;
    left = Math.max(8, Math.min(left, innerWidth - w - 8));
    pop.style.left = (left - origin.left) + "px";
    pop.style.top = (Math.max(8, top) - origin.top) + "px";
    pop.classList.remove("pending");
  }

  return { bind, unbind, placeBelow, MIN_W, MIN_H, DEFAULT_W, DEFAULT_H, KEY };
})();
