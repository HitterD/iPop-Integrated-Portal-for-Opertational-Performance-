// meeting-audio.js — sound settings and the "You're muted" check of a Meeting Room (window.ipopMeetingAudio).
// meeting-rooms.js owns the room and its tracks; this file owns what is chosen and what is heard locally:
//   get() → { ns, ec, agc, hint, quality: 'standard'|'high', qualityAuto, metered, bitrate }
//   set(patch) / reset()                       one object in localStorage["ipop.call.audio.v1"].sound, next to the
//                                              mic/speaker choice call-devices.js keeps in the same key (it keeps unknown keys)
//   captureOptions(deviceId) / publishOptions()  what the mic track is captured / published with
//   watchMuted(on, { deviceId, onChange })     "You're muted": a SEPARATE local stream, analysed in this page only
//   dismiss()                                  the prompt was closed: stay quiet for 60 s
// Nothing here sends audio anywhere: the watcher never connects its stream to a destination or a peer connection.
(function () {
  const STORE = 'ipop.call.audio.v1';
  const BITRATE = { standard: 24000, high: 48000 };   // Opus; LiveKit AudioPresets.speech / .music
  const DEFAULTS = { ns: true, ec: true, agc: true, hint: true };
  const DETECT = {
    showAfter: 1500,     // ms of voice before the prompt shows (a cough or a keyboard stays quiet)
    hideAfter: 6000,     // the prompt goes away by itself
    cooldown: 60000,     // and does not come back for a minute after it was closed
    maxAcc: 3000,        // the "voice so far" counter is capped, so a long burst of noise cannot pre-load it
    margin: 14,          // dB above the room's noise floor that counts as a voice
    minDb: -48,          // never below this, however quiet the room is
    pollMs: 100,
  };

  // ── Pure rules (node tests) ────────────────────────────────────────────────
  const flag = (v, d) => (typeof v === 'boolean' ? v : d);

  function normalize(raw) {
    const r = raw && typeof raw === 'object' ? raw : {};
    return {
      ns: flag(r.ns, DEFAULTS.ns), ec: flag(r.ec, DEFAULTS.ec), agc: flag(r.agc, DEFAULTS.agc), hint: flag(r.hint, DEFAULTS.hint),
      quality: r.quality === 'standard' || r.quality === 'high' ? r.quality : null,   // null = nobody chose: decided by the connection
    };
  }

  /// Mobile data or Data Saver. Safe where the API is missing (Safari, Firefox desktop): then it is simply "not metered".
  function metered(nav) {
    try {
      const c = nav && (nav.connection || nav.mozConnection || nav.webkitConnection);
      return !!c && (c.saveData === true || c.type === 'cellular');
    } catch { return false; }
  }

  /// High unless the connection is metered; a choice made by hand always wins.
  function resolveQuality(stored, nav) {
    if (stored === 'standard' || stored === 'high') return { quality: stored, auto: false };
    return { quality: metered(nav) ? 'standard' : 'high', auto: true };
  }

  const captureOptions = (s, deviceId) => ({
    deviceId: deviceId || undefined, echoCancellation: s.ec, noiseSuppression: s.ns, autoGainControl: s.agc,
  });

  /// LiveKit publish options for the mic track: Opus bitrate by quality, DTX (silence costs ~nothing) and RED (packet-loss cover) on.
  const publishOptions = quality => ({ audioPreset: { maxBitrate: BITRATE[quality] || BITRATE.high }, dtx: true, red: true });

  /// RMS of float samples in dBFS (-100 = silence).
  function levelDb(samples) {
    let sum = 0;
    for (let i = 0; i < samples.length; i++) sum += samples[i] * samples[i];
    const rms = Math.sqrt(sum / Math.max(1, samples.length));
    return rms > 1e-5 ? 20 * Math.log10(rms) : -100;
  }

  /// The prompt's timing, fed one level per poll. feed() returns 'show' | 'hide' | null.
  function createDetector(cfg) {
    const c = { ...DETECT, ...(cfg || {}) };
    let acc = 0, last = null, floor = -70, shownAt = 0, quietUntil = 0, visible = false;
    const quiet = now => { acc = 0; visible = false; quietUntil = now + c.cooldown; return 'hide'; };
    return {
      get visible() { return visible; },
      feed(db, now) {
        const dt = last === null ? c.pollMs : Math.min(Math.max(now - last, 0), 500);
        last = now;
        // the noise floor drops at once and climbs slowly, so steady fan noise never counts as a voice
        floor = db < floor ? db : Math.min(floor + (db - floor) * 0.0015 * (dt / c.pollMs), -40);
        const voiced = db > Math.max(c.minDb, floor + c.margin);
        acc = Math.max(0, Math.min(c.maxAcc, acc + (voiced ? dt : -dt * 0.5)));
        if (visible) return now - shownAt >= c.hideAfter ? quiet(now) : null;
        if (acc >= c.showAfter && now >= quietUntil) { visible = true; shownAt = now; return 'show'; }
        return null;
      },
      dismiss(now) { quiet(now); },
      reset() { acc = 0; visible = false; last = null; },   // unmuted: no cool-down, nothing is pending
    };
  }

  // ── Storage ────────────────────────────────────────────────────────────────
  function stored() {
    try { const v = JSON.parse(localStorage.getItem(STORE) || 'null'); return v && typeof v === 'object' ? v : {}; } catch { return {}; }
  }

  function write(sound) {
    try {
      const v = stored();
      if (sound === null) delete v.sound; else v.sound = sound;
      localStorage.setItem(STORE, JSON.stringify(v));
    } catch { /* private mode / storage full: the choice just is not remembered */ }
  }

  function get() {
    const s = normalize(stored().sound);
    const q = resolveQuality(s.quality, typeof navigator !== 'undefined' ? navigator : null);
    return { ns: s.ns, ec: s.ec, agc: s.agc, hint: s.hint, quality: q.quality, qualityAuto: q.auto, metered: metered(typeof navigator !== 'undefined' ? navigator : null), bitrate: BITRATE[q.quality] };
  }

  function set(patch) {
    const cur = normalize(stored().sound);
    const next = normalize({ ...cur, ...patch });
    write(next);
    return get();
  }

  const reset = () => { write(null); return get(); };

  // ── The "You're muted" watcher ─────────────────────────────────────────────
  // Muting a LiveKit mic track only silences it (track.enabled = false), so an analyser on it hears nothing. The watcher
  // therefore opens its OWN input while muted, analyses it here and throws the samples away; it is closed on unmute,
  // when the switch is turned off and when the meeting ends. It is never connected to a speaker or a peer connection.
  function createWatcher(env) {
    const e = env || {};
    const nowFn = e.now || (() => Date.now());
    const mediaDevices = () => (typeof navigator !== 'undefined' ? navigator.mediaDevices : null);
    let run = null, ticket = 0, det = null, notify = null, starting = false;

    function stop() {
      ++ticket; starting = false;
      if (!run) { det = null; return; }
      const r = run; run = null; det = null;
      r.stopTimer();
      r.stream.getTracks().forEach(t => t.stop());
      try { r.ctx.close(); } catch { /* already closed */ }
    }

    async function start(opts) {
      const my = ++ticket;
      const AC = e.AudioContext || (typeof window !== 'undefined' && (window.AudioContext || window.webkitAudioContext));
      const gum = e.getUserMedia || (mediaDevices()?.getUserMedia ? c => mediaDevices().getUserMedia(c) : null);
      if (!AC || !gum) return false;
      starting = true;
      let stream, ctx;
      try {
        // Echo cancellation + noise suppression ON (voices from our own speakers must not count as ours), auto gain OFF (it lifts silence).
        const audio = { echoCancellation: true, noiseSuppression: true, autoGainControl: false };
        if (opts.deviceId) audio.deviceId = { ideal: opts.deviceId };
        stream = await gum({ audio });
        if (my !== ticket) { stream.getTracks().forEach(t => t.stop()); return false; }
        ctx = new AC();
        if (ctx.state === 'suspended') ctx.resume?.().catch?.(() => {});
        const analyser = ctx.createAnalyser();
        analyser.fftSize = 1024;
        ctx.createMediaStreamSource(stream).connect(analyser);   // analyser only: no destination, nothing is played
        const buf = new Float32Array(analyser.fftSize);
        det = createDetector(e.detector);
        const set = e.setInterval || setInterval, clear = e.clearInterval || clearInterval;
        const timer = set(() => {
          analyser.getFloatTimeDomainData(buf);
          const out = det && det.feed(levelDb(buf), nowFn());
          if (out && notify) notify(out === 'show');
        }, DETECT.pollMs);
        run = { stream, ctx, stopTimer: () => clear(timer) };   // clearInterval must not be called as a method (Illegal invocation)
        return true;
      } catch {   // permission denied, no input, no AudioContext: no prompt and no error
        stream?.getTracks().forEach(t => t.stop());
        try { ctx?.close(); } catch { /* ignore */ }
        return false;
      } finally { if (my === ticket) starting = false; }
    }

    return {
      /// on = muted (and the switch is on): open the local check. Off: close it. Safe to call on every room update.
      async watch(on, opts) {
        if (!on) { const was = det && det.visible; const cb = notify; stop(); notify = null; if (was && cb) cb(false); return false; }
        notify = (opts && opts.onChange) || null;
        if (run || starting) return true;
        return start(opts || {});
      },
      /// Close the input but keep the callback: the next watch(true) opens it again (see applyToRoom).
      pause() { const was = det && det.visible, cb = notify; stop(); if (was && cb) cb(false); },
      dismiss() { if (det) det.dismiss(nowFn()); },
      get active() { return !!run; },
    };
  }

  const watcher = createWatcher();

  /// Apply the current settings to a live room WITHOUT leaving it: the mic track is re-captured (applyConstraints, else
  /// restartTrack → replaceTrack, no renegotiation) and the Opus bitrate moves on the sender. A muted track stays muted.
  async function applyToRoom(room, source, deviceId) {
    if (!room) return;
    const s = get();
    const cap = captureOptions(s, deviceId);
    Object.assign(room.options.audioCaptureDefaults, cap);
    room.options.publishDefaults.audioPreset = { maxBitrate: s.bitrate };
    const pub = room.localParticipant.getTrackPublication(source), track = pub && pub.track;
    if (!track) return;
    const want = { echoCancellation: s.ec, noiseSuppression: s.ns, autoGainControl: s.agc };
    const matches = () => { const cur = track.mediaStreamTrack.getSettings(); return Object.keys(want).every(k => cur[k] === want[k]); };
    if (!matches()) {
      // Chrome gives a second capture of the same microphone the processing of the one that is still open, so the muted
      // check's own input is closed first; the caller opens it again afterwards (it is only open while muted).
      watcher.pause();
      try { await track.applyConstraints(want); } catch { /* some browsers refuse: re-capture below */ }
      if (!matches()) { try { await track.restartTrack(cap); } catch (err) { console.warn('[IPop Calls] mic re-capture failed:', err); } }
      track.mediaStreamTrack.enabled = !pub.isMuted;   // a re-capture must never un-mute
    }
    const sender = track.sender;
    if (sender && sender.getParameters) {
      const p = sender.getParameters();
      if (p.encodings && p.encodings.length && p.encodings[0].maxBitrate !== s.bitrate) {
        p.encodings[0].maxBitrate = s.bitrate;
        await sender.setParameters(p).catch(() => {});
      }
    }
  }

  const api = {
    get, set, reset, captureOptions: deviceId => captureOptions(get(), deviceId), publishOptions: () => publishOptions(get().quality),
    watchMuted: (on, opts) => watcher.watch(on && get().hint, opts), dismiss: () => watcher.dismiss(), watching: () => watcher.active,
    applyToRoom,
  };
  api.pauseWatch = () => watcher.pause();
  if (typeof module !== 'undefined') { module.exports = { DEFAULTS, DETECT, BITRATE, normalize, metered, resolveQuality, captureOptions, publishOptions, levelDb, createDetector, createWatcher, applyToRoom }; return; }
  window.ipopMeetingAudio = api;
})();
