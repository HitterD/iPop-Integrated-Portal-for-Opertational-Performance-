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

  function clampLazySeekTime(duration) {
    if (typeof duration !== "number" || !Number.isFinite(duration) || duration <= 0) return 0.1;
    return duration > 0.05 ? Math.min(0.15, duration * 0.1) : 0;
  }

  function shouldTriggerSwipe(dx, dy, zoomScale, isZoomed) {
    if (isZoomed || (zoomScale || 1) > 1.05) return 0;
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

  function extractVideoMeta(url, opts) {
    const cfg = opts || {};
    const seekFn = typeof cfg.seekFn === "function" ? cfg.seekFn : clampSeekTime;
    const metaTimeoutMs = Number.isFinite(cfg.metaTimeoutMs) ? cfg.metaTimeoutMs : 6500;
    const seekTimeoutMs = Number.isFinite(cfg.seekTimeoutMs) ? cfg.seekTimeoutMs : 2500;

    return new Promise(resolve => {
      const v = document.createElement("video");
      if (cfg.crossOrigin) v.crossOrigin = cfg.crossOrigin;
      v.muted = true;
      v.playsInline = true;
      v.preload = cfg.preload || "auto";

      let settled = false;
      let capturing = false;
      let hasData = false;
      let width = null, height = null, durationSeconds = null;

      const finish = (posterBase64, posterUrl, unplayable, posterSize) => {
        if (settled) return;
        settled = true;
        clearTimeout(metaTimer);
        clearTimeout(seekTimer);
        v.onloadedmetadata = null;
        v.onloadeddata = null;
        v.onseeked = null;
        v.onerror = null;
        try { v.pause(); v.removeAttribute("src"); v.load(); } catch { }
        resolve({
          width, height, durationSeconds,
          posterBase64, posterUrl, posterSize: posterSize || 0,
          unplayable: Boolean(unplayable)
        });
      };

      const captureFrame = () => {
        if (settled || capturing || v.readyState < 2) return false;
        width = width || (v.videoWidth > 0 ? v.videoWidth : null);
        height = height || (v.videoHeight > 0 ? v.videoHeight : null);
        if (!width || !height) return false;
        capturing = true;
        clearTimeout(seekTimer);
        try {
          const maxEdge = 1280;
          const scale = Math.min(1, maxEdge / Math.max(width, height));
          const cw = Math.max(1, Math.round(width * scale));
          const ch = Math.max(1, Math.round(height * scale));
          const c = document.createElement("canvas");
          c.width = cw; c.height = ch;
          const ctx = c.getContext("2d");
          if (!ctx) { finish(null, null, false, 0); return true; }
          ctx.drawImage(v, 0, 0, cw, ch);
          c.toBlob(async blob => {
            if (!blob) { finish(null, null, false, 0); return; }
            try {
              const b64 = await blobToBase64(blob);
              const pUrl = URL.createObjectURL(blob);
              finish(b64, pUrl, false, blob.size);
            } catch { finish(null, null, false, 0); }
          }, "image/jpeg", 0.85);
          return true;
        } catch {
          finish(null, null, true, 0);
          return true;
        }
      };

      const metaTimer = setTimeout(() => finish(null, null, true, 0), metaTimeoutMs);
      let seekTimer = null;

      v.onerror = () => finish(null, null, true, 0);
      v.onloadedmetadata = () => {
        clearTimeout(metaTimer);
        width = v.videoWidth > 0 ? v.videoWidth : null;
        height = v.videoHeight > 0 ? v.videoHeight : null;
        durationSeconds = Number.isFinite(v.duration) && v.duration >= 0 ? v.duration : null;
        if (!width || !height) { finish(null, null, true, 0); return; }

        // If seeking stalls (e.g. WebM without Cues index), fall back to the loaded first frame.
        seekTimer = setTimeout(() => {
          if (!captureFrame()) finish(null, null, false, 0);
        }, seekTimeoutMs);
        const targetTime = seekFn(durationSeconds);
        if (targetTime <= 0.001 && (v.currentTime || 0) <= 0.001) {
          if (hasData) captureFrame();
          return;
        }
        try { v.currentTime = targetTime; }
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

  function extractRemoteVideoMeta(streamUrl, opts) {
    return extractVideoMeta(streamUrl, {
      crossOrigin: "use-credentials",
      preload: "metadata",
      seekFn: clampLazySeekTime,
      metaTimeoutMs: 10000,
      seekTimeoutMs: 6000,
      ...(opts || {})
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
      const isZoomed = Boolean((img && img._zoom && img._zoom.isZoomed) || stageEl.classList.contains("pan"));
      const dir = shouldTriggerSwipe(e.clientX - sx, e.clientY - sy, scale, isZoomed);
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

  function defaultRevokeUrl(url) {
    if (typeof url === "string" && url.startsWith("blob:") && typeof URL !== "undefined" && typeof URL.revokeObjectURL === "function") {
      try { URL.revokeObjectURL(url); } catch { }
    }
  }

  function createLazyVideoQueue(options) {
    const opts = options || {};
    const idleDelayMs = Number.isFinite(opts.idleDelayMs) ? opts.idleDelayMs : 120;
    const idleTimeoutMs = Number.isFinite(opts.idleTimeoutMs) ? opts.idleTimeoutMs : 300;
    const revokeUrl = typeof opts.revokeUrl === "function" ? opts.revokeUrl : defaultRevokeUrl;
    const waitIdle = typeof opts.waitIdle === "function"
      ? opts.waitIdle
      : () => new Promise(resolve => {
          const done = () => setTimeout(resolve, idleDelayMs);
          if (typeof requestIdleCallback === "function") {
            requestIdleCallback(done, { timeout: idleTimeoutMs });
          } else {
            done();
          }
        });

    const failed = new Set();
    const completed = new Map();
    const queued = new Map();
    const order = [];
    let running = false;
    let activeId = null;
    let generation = 0;

    async function drain() {
      if (running) return;
      running = true;
      try {
        while (order.length > 0) {
          const id = order.shift();
          const taskFn = queued.get(id);
          if (!taskFn) continue;
          queued.delete(id);
          if (failed.has(id) || completed.has(id)) continue;

          const runGen = generation;
          await waitIdle();
          if (runGen !== generation || failed.has(id) || completed.has(id)) continue;

          activeId = id;
          try {
            await taskFn();
          } catch {
            if (runGen === generation) failed.add(id);
          } finally {
            if (activeId === id) activeId = null;
          }
        }
      } finally {
        running = false;
        if (order.length > 0) drain();
      }
    }

    return {
      enqueue(id, taskFn) {
        if (!id || typeof taskFn !== "function") return false;
        if (failed.has(id) || completed.has(id) || queued.has(id) || activeId === id) return false;
        queued.set(id, taskFn);
        order.push(id);
        drain();
        return true;
      },
      cancel(id) { return queued.delete(id); },
      markFailed(id) { if (id) { queued.delete(id); failed.add(id); } },
      hasFailed(id) { return failed.has(id); },
      markCompleted(id, meta) {
        if (!id) return;
        queued.delete(id);
        const next = meta || {};
        const prev = completed.get(id);
        if (prev && prev.posterUrl && prev.posterUrl !== next.posterUrl) {
          revokeUrl(prev.posterUrl);
        }
        completed.set(id, next);
      },
      getCompleted(id) { return completed.get(id) || null; },
      evict(id) {
        if (!id) return false;
        queued.delete(id);
        const prev = completed.get(id);
        if (prev && prev.posterUrl) revokeUrl(prev.posterUrl);
        return completed.delete(id);
      },
      isCurrent(gen) { return gen === generation; },
      getGeneration() { return generation; },
      stats() { return { pending: queued.size, activeId, failedCount: failed.size, completedCount: completed.size, running, generation }; },
      clear() {
        generation++;
        for (const prev of completed.values()) {
          if (prev && prev.posterUrl) revokeUrl(prev.posterUrl);
        }
        queued.clear();
        order.length = 0;
        failed.clear();
        completed.clear();
        activeId = null;
      }
    };
  }

  function parsePrepResult(prep) {
    if (prep === null || prep === undefined) return { status: "aborted", url: null };
    if (typeof prep === "string") return { status: prep ? "ready" : "aborted", url: prep || null };
    if (typeof prep === "object") {
      const url = prep.url || prep.Url || null;
      const rawStatus = prep.status || prep.Status || (url ? "ready" : "aborted");
      return { status: String(rawStatus).toLowerCase(), url };
    }
    return { status: "aborted", url: null };
  }

  function createLazyVideoController(options) {
    const opts = options || {};
    const revokeUrl = typeof opts.revokeUrl === "function" ? opts.revokeUrl : defaultRevokeUrl;
    const queue = opts.queue || createLazyVideoQueue({ revokeUrl });
    const extractMeta = typeof opts.extractMeta === "function" ? opts.extractMeta : extractRemoteVideoMeta;
    const createObserver = typeof opts.createObserver === "function"
      ? opts.createObserver
      : (cb => (typeof IntersectionObserver !== "undefined"
          ? new IntersectionObserver(cb, { rootMargin: "120px 0px", threshold: 0.01 })
          : null));

    const observedTargets = new WeakMap();
    const targetsById = new Map();
    const visibleById = new Map();
    let lazyObserver = null;

    function unobserveLazyVideo(el) {
      if (!el) return;
      const info = observedTargets.get(el);
      if (!info) return;
      observedTargets.delete(el);
      if (lazyObserver) lazyObserver.unobserve(el);

      const { id } = info;
      const vis = visibleById.get(id);
      if (vis) {
        vis.delete(el);
        if (vis.size === 0) visibleById.delete(id);
      }
      const set = targetsById.get(id);
      if (set) {
        set.delete(el);
        if (set.size === 0) {
          targetsById.delete(id);
          queue.cancel(id);
        }
      }
    }

    function unobserveAllForId(id) {
      const set = targetsById.get(id);
      if (!set) return;
      for (const el of Array.from(set)) {
        if (lazyObserver) lazyObserver.unobserve(el);
        observedTargets.delete(el);
      }
      targetsById.delete(id);
      visibleById.delete(id);
      queue.cancel(id);
    }

    function hasConnectedTarget(id) {
      const set = targetsById.get(id);
      if (!set || set.size === 0) return false;
      for (const el of set) {
        if (el && el.isConnected !== false) return true;
      }
      return false;
    }

    function enqueueIfStillNeeded(id) {
      const vis = visibleById.get(id);
      if (vis && vis.size > 0) {
        queue.enqueue(id, () => runLazyExtractForId(id));
      } else if (!lazyObserver && hasConnectedTarget(id)) {
        queue.enqueue(id, () => runLazyExtractForId(id));
      }
    }

    async function runLazyExtractForId(id) {
      const gen = queue.getGeneration();
      const set = targetsById.get(id);
      if (!set || set.size === 0) return;
      let primary = null;
      for (const el of set) {
        if (el && el.isConnected !== false) {
          const info = observedTargets.get(el);
          if (info && info.dotNetRef) { primary = { el, dotNetRef: info.dotNetRef }; break; }
        }
      }
      if (!primary) return;

      let prep = null;
      let prepThrew = false;
      try {
        prep = await primary.dotNetRef.invokeMethodAsync("PrepareLazyVideoStreamAsync");
      } catch {
        prepThrew = true;
      }
      if (!queue.isCurrent(gen)) return;

      if (prepThrew) {
        unobserveLazyVideo(primary.el);
        enqueueIfStillNeeded(id);
        return;
      }

      const parsed = parsePrepResult(prep);
      if (parsed.status === "aborted") {
        unobserveLazyVideo(primary.el);
        enqueueIfStillNeeded(id);
        return;
      }
      if (parsed.status !== "ready" || !parsed.url) {
        queue.markFailed(id);
        unobserveAllForId(id);
        return;
      }

      if (!targetsById.has(id) || primary.el.isConnected === false) {
        unobserveLazyVideo(primary.el);
        enqueueIfStillNeeded(id);
        return;
      }

      const meta = await extractMeta(parsed.url);
      if (!queue.isCurrent(gen)) {
        if (meta && meta.posterUrl) revokeUrl(meta.posterUrl);
        return;
      }

      if (!meta || meta.unplayable || !meta.posterBase64) {
        if (meta && meta.posterUrl) revokeUrl(meta.posterUrl);
        if (hasConnectedTarget(id)) {
          queue.markFailed(id);
        }
        unobserveAllForId(id);
        return;
      }

      const cached = {
        width: meta.width,
        height: meta.height,
        durationSeconds: meta.durationSeconds,
        posterUrl: meta.posterUrl,
        posterSize: meta.posterSize || 0
      };
      queue.markCompleted(id, cached);

      const currentSet = targetsById.get(id);
      const others = [];
      if (currentSet) {
        for (const el of Array.from(currentSet)) {
          if (el === primary.el || (el && el.isConnected === false)) continue;
          const info = observedTargets.get(el);
          if (info && info.dotNetRef) others.push(info.dotNetRef);
        }
      }

      try {
        await primary.dotNetRef.invokeMethodAsync("ApplyLazyVideoMetaAsync", meta);
      } catch { }
      for (const otherRef of others) {
        try { await otherRef.invokeMethodAsync("ApplyCachedLazyVideoMetaAsync", cached); } catch { }
      }
      unobserveAllForId(id);
    }

    function ensureLazyObserver() {
      if (lazyObserver) return lazyObserver;
      lazyObserver = createObserver(entries => {
        for (const entry of entries) {
          const info = observedTargets.get(entry.target);
          if (!info) continue;
          const { id, dotNetRef } = info;
          if (entry.isIntersecting) {
            if (queue.hasFailed(id)) {
              unobserveLazyVideo(entry.target);
              continue;
            }
            const cached = queue.getCompleted(id);
            if (cached) {
              unobserveLazyVideo(entry.target);
              dotNetRef.invokeMethodAsync("ApplyCachedLazyVideoMetaAsync", cached).catch(() => { });
              continue;
            }
            let vis = visibleById.get(id);
            if (!vis) { vis = new Set(); visibleById.set(id, vis); }
            vis.add(entry.target);
            queue.enqueue(id, () => runLazyExtractForId(id));
          } else {
            const vis = visibleById.get(id);
            if (vis) {
              vis.delete(entry.target);
              if (vis.size === 0) {
                visibleById.delete(id);
                queue.cancel(id);
              }
            }
          }
        }
      });
      return lazyObserver;
    }

    function observeLazyVideo(el, attachmentId, dotNetRef) {
      if (!el || !attachmentId || !dotNetRef) return false;
      const id = String(attachmentId);
      if (queue.hasFailed(id)) return false;

      const cached = queue.getCompleted(id);
      if (cached) {
        unobserveLazyVideo(el);
        dotNetRef.invokeMethodAsync("ApplyCachedLazyVideoMetaAsync", cached).catch(() => { });
        return true;
      }

      const existing = observedTargets.get(el);
      if (existing && existing.id === id && existing.dotNetRef === dotNetRef) return true;

      unobserveLazyVideo(el);
      observedTargets.set(el, { id, dotNetRef });
      let set = targetsById.get(id);
      if (!set) { set = new Set(); targetsById.set(id, set); }
      set.add(el);

      const obs = ensureLazyObserver();
      if (obs) {
        obs.observe(el);
      } else {
        queue.enqueue(id, () => runLazyExtractForId(id));
      }
      return true;
    }

    function evictLazyVideo(attachmentId) {
      if (!attachmentId) return false;
      return queue.evict(String(attachmentId));
    }

    function clearLazyCache() {
      for (const id of Array.from(targetsById.keys())) {
        unobserveAllForId(id);
      }
      queue.clear();
    }

    return {
      queue,
      observeLazyVideo,
      unobserveLazyVideo,
      evictLazyVideo,
      clearLazyCache,
      runLazyExtractForId
    };
  }

  const defaultLazyController = createLazyVideoController();

  const api = {
    classifyKind, formatDuration, clampSeekTime, clampLazySeekTime, shouldTriggerSwipe,
    extractVideoMeta, extractRemoteVideoMeta, extractBatchMeta,
    createLazyVideoQueue, createLazyVideoController,
    observeLazyVideo: defaultLazyController.observeLazyVideo,
    unobserveLazyVideo: defaultLazyController.unobserveLazyVideo,
    evictLazyVideo: defaultLazyController.evictLazyVideo,
    clearLazyCache: defaultLazyController.clearLazyCache,
    bindPlayer, unbindPlayer,
    togglePlay, seekTo, setSpeed, toggleMute, toggleFullscreen, togglePip,
    bindStageSwipe, unbindStageSwipe, scrollFilmstripActive
  };

  if (typeof window !== "undefined") window.ipopVideoGallery = api;
  if (typeof module !== "undefined" && module.exports) module.exports = api;
})(typeof globalThis !== "undefined" ? globalThis : this);
