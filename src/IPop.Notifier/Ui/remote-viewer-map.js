// Viewer → user's screen coordinates (hotfix 1.8.3). The <video> element keeps the picture's aspect ratio inside a
// box of another shape: "contain" (Fit) adds bars, "cover" (Fill) crops, "none" (1:1) shows it at its own size. The
// point the helper clicks must be measured on the picture itself, never on the element box.
(function () {
  function toPicture(rect, vw, vh, fit, clientX, clientY) {
    if (!vw || !vh || !rect.width || !rect.height) return null;
    // Every CSS object-fit value (the viewer sets contain / cover / none; fill and scale-down are handled anyway).
    const contain = Math.min(rect.width / vw, rect.height / vh);
    let pw, ph;
    if (fit === 'fill') { pw = rect.width; ph = rect.height; }
    else {
      const s = fit === 'cover' ? Math.max(rect.width / vw, rect.height / vh)
        : fit === 'none' ? 1
        : fit === 'scale-down' ? Math.min(1, contain)
        : contain; // contain (and anything unknown)
      pw = vw * s; ph = vh * s;
    }
    const left = rect.left + (rect.width - pw) / 2, top = rect.top + (rect.height - ph) / 2;
    const x = (clientX - left) / pw, y = (clientY - top) / ph;
    return x < 0 || y < 0 || x > 1 || y > 1 ? null : { x, y };
  }
  const api = { toPicture };
  if (typeof module !== 'undefined') module.exports = api; else window.viewerMap = api;
})();
