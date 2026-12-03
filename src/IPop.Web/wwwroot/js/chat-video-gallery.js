/* Video metadata/poster extraction, custom lightbox video player, swipe & filmstrip helpers (BIGIS #21). */
(function (root) {
  "use strict";

  const VIDEO_EXTS = new Set([".mp4", ".m4v", ".webm", ".mov", ".avi", ".mkv", ".wmv", ".flv", ".3gp", ".mpeg", ".mpg", ".ogv"]);
  const IMAGE_EXTS = new Set([".jpg", ".jpeg", ".jpe", ".png", ".gif", ".webp", ".bmp", ".tif", ".tiff", ".svg", ".avif"]);

  function extOf(name) {
    const s = String(name || "");
    const i = s.lastIndexOf(".");
    return i < 0 ? "" : s.slice(i).toLowerCase();
  }

  function classifyKind(mime, name) {
    const m = String(mime || "").trim().toLowerCase();
    const ext = extOf(name);
    if (ext === ".heic" || ext === ".heif" || m === "image/heic" || m === "image/heif") return "other";
    if (m.startsWith("image/") || IMAGE_EXTS.has(ext)) return "image";
    if (m.startsWith("video/") || VIDEO_EXTS.has(ext)) return "video";
    return "other";
  }

  function formatDuration(sec) {
    if (typeof sec !== "number" || !Number.isFinite(sec) || sec < 0) return "0:00";
    const total = Math.floor(sec);
    const h = Math.floor(total / 3600);
    const m = Math.floor((total % 3600) / 60);
    const s = total % 60;
    const pad = n => (n < 10 ? "0" + n : String(n));
    return h > 0 ? `${h}:${pad(m)}:${pad(s)}` : `${m}:${pad(s)}`;
  }

  function clampSeekTime(duration) {
    if (typeof duration !== "number" || !Number.isFinite(duration) || duration <= 0) return 0.1;
    return duration > 0.25 ? Math.min(0.5, duration * 0.15) : 0.05;
  }

  function shouldTriggerSwipe(dx, dy, zoomScale) {
    if ((zoomScale || 1) > 1.05) return 0;
    if (Math.abs(dx) < 52 || Math.abs(dx) < Math.abs(dy) * 1.4) return 0;
    return dx < 0 ? 1 : -1;
  }

  function blobToBase64(blob) {
    return new Promise((resolve, reject) => {
      const reader = new FileReader();
      reader.onload = () => {
        const res = String(reader.result || "");
        const comma = res.indexOf(",");
        resolve(comma >= 0 ? res.slice(comma + 1) : res);
      };
      reader.onerror = () => reject(new Error("read_failed"));
      reader.readAsDataURL(blob);
    });
  }

  function readImageMeta(url) {
    return new Promise(resolve => {
      const img = new Image();
      const timer = setTimeout(() => { cleanup(); resolve({ width: null, height: null }); }, 2000);
      function cleanup() { clearTimeout(timer); img.onload = null; img.onerror = null; }
      img.onload = () => {
        const out = { width: img.naturalWidth || null, height: img.naturalHeight || null };
        cleanup();
        resolve(out);
      };
      img.onerror = () => { cleanup(); resolve({ width: null, height: null }); };
      img.src = url;
    });
  }

  function extractVideoMeta(url) {
    return new Promise(resolve => {
      const v = document.createElement("video");
      v.muted = true;
      v.playsInline = true;
      v.preload = "auto";

      let settled = false;
      let capturing = false;
      let hasData = false;
      let width = null, height = null, durationSeconds = null;

      const finish = (posterBase64, posterUrl, unplayable) => {
        if (settled) return;
        settled = true;
        clearTimeout(metaTimer);
        clearTimeout(seekTimer);
        v.onloadedmetadata = null;
        v.onloadeddata = null;
        v.onseeked = null;
        v.onerror = null;
        try { v.pause(); v.removeAttribute("src"); v.load(); } catch { }
        resolve({ width, height, durationSeconds, posterBase64, posterUrl, unplayable: Boolean(unplayable) });
      };

      const captureFrame = () => {
        if (settled || capturing || v.readyState < 2 || !width || !height) return false;
        capturing = true;
        clearTimeout(seekTimer);
        try {
          const maxEdge = 640;
          const scale = Math.min(1, maxEdge / Math.max(width, height));
          const cw = Math.max(1, Math.round(width * scale));
          const ch = Math.max(1, Math.round(height * scale));
          const c = document.createElement("canvas");
          c.width = cw; c.height = ch;
          const ctx = c.getContext("2d");
          if (!ctx) { finish(null, null, false); return true; }
          ctx.drawImage(v, 0, 0, cw, ch);
          c.toBlob(async blob => {
            if (!blob) { finish(null, null, false); return; }
            try {
              const b64 = await blobToBase64(blob);
              const pUrl = URL.createObjectURL(blob);
              finish(b64, pUrl, false);
            } catch { finish(null, null, false); }
          }, "image/jpeg", 0.82);
          return true;
        } catch {
          finish(null, null, false);
          return true;
        }
      };

      const metaTimer = setTimeout(() => finish(null, null, true), 4500);
      let seekTimer = null;

      v.onerror = () => finish(null, null, true);
      v.onloadedmetadata = () => {
        clearTimeout(metaTimer);
        width = v.videoWidth > 0 ? v.videoWidth : null;
        height = v.videoHeight > 0 ? v.videoHeight : null;
        durationSeconds = Number.isFinite(v.duration) && v.duration >= 0 ? v.duration : null;
        if (!width || !height) { finish(null, null, true); return; }

        // If seeking stalls (e.g. WebM without Cues index), fall back to the loaded first frame.
        seekTimer = setTimeout(() => {
          if (!captureFrame()) finish(null, null, false);
        }, 2500);
        try { v.currentTime = clampSeekTime(durationSeconds); }
        catch {
          if (hasData) captureFrame();
        }
      };

      v.onloadeddata = () => {
        hasData = true;
        if (seekTimer === null) return;
        setTimeout(() => {
          if (!settled && !capturing && hasData) captureFrame();
        }, 700);
      };

      v.onseeked = () => { captureFrame(); };

      v.src = url;
    });
  }

  function resolveInputFiles(inputEl) {
    if (inputEl && inputEl.files && inputEl.files.length) return inputEl.files;
    const inputs = document.querySelectorAll('.composer-wrap input[type="file"]');
    for (const el of inputs) {
      if (el.files && el.files.length) return el.files;
    }
    return null;
  }

  async function extractBatchMeta(inputEl, indices) {
    const files = resolveInputFiles(inputEl);
    if (!files || !Array.isArray(indices)) return [];
    const results = [];
    for (const idx of indices) {
      const f = files[idx];
      if (!f) continue;
      const kind = classifyKind(f.type, f.name);
      if (kind === "image") {
        const localUrl = URL.createObjectURL(f);
        const dim = await readImageMeta(localUrl);
        results.push({ index: idx, kind, width: dim.width, height: dim.height, durationSeconds: null, posterBase64: null, posterUrl: localUrl, localPreviewUrl: localUrl });
      } else if (kind === "video") {
        const localUrl = URL.createObjectURL(f);
        const meta = await extractVideoMeta(localUrl);
        results.push({
          index: idx, kind,
          width: meta.width, height: meta.height, durationSeconds: meta.durationSeconds,
          posterBase64: meta.posterBase64, posterUrl: meta.posterUrl, localPreviewUrl: localUrl,
          unplayable: meta.unplayable
        });
      } else {
        results.push({ index: idx, kind: "other", width: null, height: null, durationSeconds: null, posterBase64: null, posterUrl: null, localPreviewUrl: null });
      }
    }
    return results;
  }

  function bindPlayer(videoEl, hostEl, dotNetRef) {
    if (!videoEl || !hostEl) return;
    if (videoEl._vpClean) videoEl._vpClean();

    let idleTimer = null;
    const resetIdle = () => {
      hostEl.classList.remove("idle");
      clearTimeout(idleTimer);
      if (!videoEl.paused && !videoEl.ended) {
        idleTimer = setTimeout(() => hostEl.classList.add("idle"), 2600);
      }
    };

    const syncScrub = () => {
      const dur = Number.isFinite(videoEl.duration) ? videoEl.duration : 0;
      const cur = Number.isFinite(videoEl.currentTime) ? videoEl.currentTime : 0;
      const scrub = hostEl.querySelector(".lb-scrubber");
      if (scrub) {
        if (dur > 0) scrub.max = String(dur);
        scrub.value = String(cur);
        const pct = dur > 0 ? Math.min(100, Math.max(0, (cur / dur) * 100)) : 0;
        scrub.style.setProperty("--vp-pct", pct.toFixed(2) + "%");
      }
      const tm = hostEl.querySelector(".lb-vc-time");
      if (tm) {
        const curEl = tm.querySelector(".lb-vc-cur");
        if (curEl) {
          curEl.textContent = formatDuration(cur);
          const durEl = tm.querySelector(".lb-vc-dur");
          if (durEl && dur > 0) durEl.textContent = formatDuration(dur);
        } else {
          tm.textContent = `${formatDuration(cur)} / ${formatDuration(dur)}`;
        }
      }
    };

    const notify = () => {
      if (!dotNetRef) return;
      const dur = Number.isFinite(videoEl.duration) ? videoEl.duration : 0;
      const cur = Number.isFinite(videoEl.currentTime) ? videoEl.currentTime : 0;
      dotNetRef.invokeMethodAsync("OnPlayerState", !videoEl.paused && !videoEl.ended, Boolean(videoEl.muted), Number(videoEl.playbackRate || 1), dur, cur).catch(() => { });
    };

    const onPlay = () => { resetIdle(); notify(); };
    const onPause = () => { clearTimeout(idleTimer); hostEl.classList.remove("idle"); notify(); };
    const onMeta = () => { syncScrub(); notify(); };
    const onMove = () => resetIdle();

    videoEl.addEventListener("timeupdate", syncScrub);
    videoEl.addEventListener("loadedmetadata", onMeta);
    videoEl.addEventListener("durationchange", onMeta);
    videoEl.addEventListener("play", onPlay);
    videoEl.addEventListener("pause", onPause);
    videoEl.addEventListener("ended", onPause);
    videoEl.addEventListener("seeked", notify);
    videoEl.addEventListener("volumechange", notify);
    videoEl.addEventListener("ratechange", notify);
    hostEl.addEventListener("mousemove", onMove);
    hostEl.addEventListener("touchstart", onMove, { passive: true });
    syncScrub();

    videoEl._vpClean = () => {
      clearTimeout(idleTimer);
      videoEl.removeEventListener("timeupdate", syncScrub);
      videoEl.removeEventListener("loadedmetadata", onMeta);
      videoEl.removeEventListener("durationchange", onMeta);
      videoEl.removeEventListener("play", onPlay);
      videoEl.removeEventListener("pause", onPause);
      videoEl.removeEventListener("ended", onPause);
      videoEl.removeEventListener("seeked", notify);
      videoEl.removeEventListener("volumechange", notify);
      videoEl.removeEventListener("ratechange", notify);
      hostEl.removeEventListener("mousemove", onMove);
      hostEl.removeEventListener("touchstart", onMove);
      delete videoEl._vpClean;
    };
  }

  function unbindPlayer(videoEl) { if (videoEl && videoEl._vpClean) videoEl._vpClean(); }
  function togglePlay(videoEl) { if (!videoEl) return; if (videoEl.paused || videoEl.ended) videoEl.play().catch(() => { }); else videoEl.pause(); }
  function seekTo(videoEl, sec) { if (videoEl && Number.isFinite(+sec)) videoEl.currentTime = +sec; }
  function setSpeed(videoEl, rate) { if (videoEl && Number.isFinite(+rate)) videoEl.playbackRate = +rate; }
  function toggleMute(videoEl) { if (videoEl) videoEl.muted = !videoEl.muted; }
  function toggleFullscreen(hostEl) {
    if (!hostEl) return;
    if (document.fullscreenElement) document.exitFullscreen?.().catch(() => { });
    else hostEl.requestFullscreen?.().catch(() => { });
  }
  async function togglePip(videoEl) {
    if (!videoEl) return false;
    try {
      if (document.pictureInPictureElement === videoEl) { await document.exitPictureInPicture(); return true; }
      if (document.pictureInPictureEnabled && videoEl.requestPictureInPicture) { await videoEl.requestPictureInPicture(); return true; }
    } catch { }
    return false;
  }

  function bindStageSwipe(stageEl, dotNetRef) {
    if (!stageEl || !dotNetRef) return;
    if (stageEl._swipeClean) stageEl._swipeClean();
    let sx = 0, sy = 0, tracking = false;
    const onDown = e => {
      if (e.pointerType === "mouse" || e.target.closest("button, input, .lb-vid-controls, .lb-vid-top, .lb-nav, .av-doc, .av-sheet, iframe")) return;
      tracking = true; sx = e.clientX; sy = e.clientY;
    };
    const onUp = e => {
      if (!tracking) return;
      tracking = false;
      const img = stageEl.querySelector("img.av-image");
      const scale = img && img._zoom ? img._zoom.scale : 1;
      const dir = shouldTriggerSwipe(e.clientX - sx, e.clientY - sy, scale);
      if (dir !== 0) dotNetRef.invokeMethodAsync("OnSwipeNavigate", dir).catch(() => { });
    };
    stageEl.addEventListener("pointerdown", onDown, { passive: true });
    stageEl.addEventListener("pointerup", onUp, { passive: true });
    stageEl.addEventListener("pointercancel", () => { tracking = false; }, { passive: true });
    stageEl._swipeClean = () => {
      stageEl.removeEventListener("pointerdown", onDown);
      stageEl.removeEventListener("pointerup", onUp);
      delete stageEl._swipeClean;
    };
  }

  function unbindStageSwipe(stageEl) { if (stageEl && stageEl._swipeClean) stageEl._swipeClean(); }

  function scrollFilmstripActive(stripEl) {
    if (!stripEl) return;
    const active = stripEl.querySelector(".lb-strip-item.active");
    if (active) active.scrollIntoView({ behavior: "smooth", inline: "center", block: "nearest" });
  }

  const api = {
    classifyKind, formatDuration, clampSeekTime, shouldTriggerSwipe,
    extractBatchMeta, bindPlayer, unbindPlayer,
    togglePlay, seekTo, setSpeed, toggleMute, toggleFullscreen, togglePip,
    bindStageSwipe, unbindStageSwipe, scrollFilmstripActive
  };

  if (typeof window !== "undefined") window.ipopVideoGallery = api;
  if (typeof module !== "undefined" && module.exports) module.exports = api;
})(typeof globalThis !== "undefined" ? globalThis : this);
