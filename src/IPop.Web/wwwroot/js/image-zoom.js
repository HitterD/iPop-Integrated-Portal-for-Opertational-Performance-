// Layout-based sharp image zoom & pan for AttachmentViewer (no transform/will-change bitmap blur).
// Pure helpers exported for Node unit tests; attaches window.ipopImageZoom in browsers.
(function (root) {
  'use strict';

  const STEPS = [0.05, 0.1, 0.25, 0.33, 0.5, 0.67, 0.75, 1, 1.5, 2, 3, 4];
  const MAX_SCALE = 4;
  const EPS = 0.001;

  function computeFitScale(availW, availH, nw, nh) {
    if (!(availW > 0 && availH > 0 && nw > 0 && nh > 0)) return 1;
    return Math.min(1, availW / nw, availH / nh);
  }

  function clampScale(scale, fit) {
    const hasFit = typeof fit === 'number' && Number.isFinite(fit) && fit > 0;
    const min = Math.min(MAX_SCALE, hasFit ? Math.max(0.001, fit) : 0.05);
    return Math.max(min, Math.min(MAX_SCALE, scale));
  }

  function nextZoomStep(scale, fit) {
    const next = STEPS.find(v => v > scale + EPS);
    return clampScale(next ?? MAX_SCALE, fit);
  }

  function prevZoomStep(scale, fit) {
    for (let i = STEPS.length - 1; i >= 0; i--) {
      if (STEPS[i] < scale - EPS && STEPS[i] >= fit - EPS) return clampScale(STEPS[i], fit);
    }
    return clampScale(fit, fit);
  }

  function formatZoomState(scale, fit, nw, nh) {
    const s = clampScale(scale, fit);
    const hasFit = typeof fit === 'number' && Number.isFinite(fit) && fit > 0;
    const isZoomed = hasFit ? s > fit + EPS : false;
    const isActual = Math.abs(s - 1) < EPS;
    return {
      scale: s,
      fit,
      naturalWidth: nw || 0,
      naturalHeight: nh || 0,
      width: nw > 0 ? Math.max(1, Math.round(nw * s)) : 0,
      height: nh > 0 ? Math.max(1, Math.round(nh * s)) : 0,
      pct: Math.max(1, Math.round(s * 100)),
      isFit: !isZoomed,
      isActual,
      isZoomed,
    };
  }

  if (typeof module === 'object' && module.exports) {
    module.exports = { STEPS, computeFitScale, clampScale, nextZoomStep, prevZoomStep, formatZoomState };
  }
  if (!root || !root.document) return;

  function stageAvailableSize(stage) {
    const cs = getComputedStyle(stage);
    const w = stage.clientWidth - (parseFloat(cs.paddingLeft) || 0) - (parseFloat(cs.paddingRight) || 0);
    const h = stage.clientHeight - (parseFloat(cs.paddingTop) || 0) - (parseFloat(cs.paddingBottom) || 0);
    return { w: Math.max(1, w), h: Math.max(1, h) };
  }

  function bind(img, stage, dotNetRef) {
    if (!img) return null;
    if (img._zoomClean) img._zoomClean();
    stage = stage || img.closest('.av-stage');
    if (!stage) return null;

    img.style.willChange = 'auto';
    img.style.transform = '';
    img.classList.add('sized');

    const z = img._zoom = {
      scale: 1,
      fit: 1,
      nw: img.naturalWidth || 0,
      nh: img.naturalHeight || 0,
      isZoomed: false,
      isActual: false,
      lastKey: '',
    };

    function notify(st) {
      const key = `${st.pct}|${st.isFit}|${st.isActual}|${st.naturalWidth}|${st.naturalHeight}`;
      if (key === z.lastKey) return;
      z.lastKey = key;
      if (dotNetRef) dotNetRef.invokeMethodAsync('OnImageZoomState', st).catch(() => { });
    }

    function apply(targetScale, anchor) {
      z.nw = img.naturalWidth || z.nw;
      z.nh = img.naturalHeight || z.nh;
      if (!z.nw || !z.nh) return formatZoomState(1, 1, 0, 0);

      const { w, h } = stageAvailableSize(stage);
      const fit = computeFitScale(w, h, z.nw, z.nh);
      const s = targetScale <= 0 ? fit : clampScale(targetScale, fit);
      const st = formatZoomState(s, fit, z.nw, z.nh);
      const prev = { y: stage.scrollTop, h: stage.scrollHeight };

      z.scale = st.scale;
      z.fit = st.fit;
      z.isZoomed = st.isZoomed;
      z.isActual = st.isActual;

      img.style.width = st.width + 'px';
      img.style.height = st.height + 'px';
      stage.classList.toggle('pan', st.isZoomed);

      if (!st.isZoomed) {
        stage.scrollLeft = 0;
        stage.scrollTop = 0;
      } else if (anchor === 'top') {
        stage.scrollLeft = Math.max(0, Math.round((stage.scrollWidth - stage.clientWidth) / 2));
        stage.scrollTop = 0;
      } else {
        stage.scrollLeft = Math.max(0, Math.round((stage.scrollWidth - stage.clientWidth) / 2));
        stage.scrollTop = prev.h > 0 ? Math.round(prev.y * stage.scrollHeight / prev.h) : 0;
      }

      notify(st);
      return st;
    }

    let drag = null;
    const onPointerDown = e => {
      if (e.pointerType !== 'mouse' || e.button !== 0 || !stage.classList.contains('pan')) return;
      if (e.target.closest('button')) return;
      e.preventDefault();
      drag = { x: e.clientX, y: e.clientY, l: stage.scrollLeft, t: stage.scrollTop };
      stage.style.cursor = 'grabbing';
    };
    const onPointerMove = e => {
      if (!drag) return;
      stage.scrollLeft = drag.l - (e.clientX - drag.x);
      stage.scrollTop = drag.t - (e.clientY - drag.y);
    };
    const onPointerUp = () => {
      if (!drag) return;
      drag = null;
      stage.style.cursor = '';
    };
    const onDblClick = e => {
      if (e.target.closest('button')) return;
      e.preventDefault();
      apply(z.isActual ? 0 : 1, 'top');
    };
    const onWheel = e => {
      const canScrollY = stage.classList.contains('pan') && stage.scrollHeight > stage.clientHeight + 1;
      if (canScrollY && !e.ctrlKey && !e.metaKey) return;
      e.preventDefault();
      const factor = e.deltaY < 0 ? 1.2 : 1 / 1.2;
      const next = z.scale * factor;
      apply(next <= z.fit + EPS ? 0 : next);
    };
    const onLoad = () => apply(0, 'top');

    stage.addEventListener('pointerdown', onPointerDown);
    root.addEventListener('pointermove', onPointerMove);
    root.addEventListener('pointerup', onPointerUp);
    root.addEventListener('pointercancel', onPointerUp);
    stage.addEventListener('dblclick', onDblClick);
    stage.addEventListener('wheel', onWheel, { passive: false });

    const ro = typeof root.ResizeObserver === 'function'
      ? new root.ResizeObserver(() => { if (z.nw && z.nh) apply(z.isZoomed ? z.scale : 0); })
      : null;
    ro?.observe(stage);

    if (img.complete && img.naturalWidth > 0) apply(0, 'top');
    else img.addEventListener('load', onLoad, { once: true });

    img._zoomApply = apply;
    img._zoomClean = () => {
      img.removeEventListener('load', onLoad);
      stage.removeEventListener('pointerdown', onPointerDown);
      root.removeEventListener('pointermove', onPointerMove);
      root.removeEventListener('pointerup', onPointerUp);
      root.removeEventListener('pointercancel', onPointerUp);
      stage.removeEventListener('dblclick', onDblClick);
      stage.removeEventListener('wheel', onWheel);
      ro?.disconnect();
      stage.classList.remove('pan');
      stage.style.cursor = '';
      img.classList.remove('sized');
      img.style.width = '';
      img.style.height = '';
      delete img._zoomApply;
      delete img._zoomClean;
      delete img._zoom;
    };
    return formatZoomState(z.scale, z.fit, z.nw, z.nh);
  }

  function step(img, dir) {
    if (!img || !img._zoomApply || !img._zoom) return null;
    const target = dir > 0
      ? nextZoomStep(img._zoom.scale, img._zoom.fit)
      : prevZoomStep(img._zoom.scale, img._zoom.fit);
    return img._zoomApply(target <= img._zoom.fit + EPS ? 0 : target);
  }

  function fit(img) {
    return img && img._zoomApply ? img._zoomApply(0, 'top') : null;
  }

  function toggleActual(img) {
    if (!img || !img._zoomApply || !img._zoom) return null;
    return img._zoomApply(img._zoom.isActual ? 0 : 1, 'top');
  }

  function unbind(img) {
    if (img && img._zoomClean) img._zoomClean();
  }

  root.ipopImageZoom = { bind, unbind, step, fit, toggleActual };
})(typeof window !== 'undefined' ? window : null);
