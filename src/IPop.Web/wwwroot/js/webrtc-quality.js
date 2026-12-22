// webrtc-quality.js: adaptive video quality for 1:1 calls (mockup call-video-share 11, architecture.md section 5).
// The voice always comes first. My camera climbs and falls on one ladder (L0 720p30 .. L3 270p15); a poor voice link
// pauses my camera ("Video paused", the L4 step) so the two of you can still hear each other. Mobile data ("Low data"
// chip, no switch to find) starts at L2 and never goes above L1; while a screen is shared the face drops to 270p15.
// What moves the ladder: the link's own estimate (candidate-pair availableOutgoingBitrate) and my video's loss / round
// trip. NOT qualityLimitationReason: Chrome reports "bandwidth" through every ramp-up, which once locked calls at 300 kbps.
// Everything is sender.setParameters on the camera / screen slots of webrtc-video.js: no renegotiation, no new track.
//   flags()          { lowData, videoPaused } for the call screen (webrtc-video.js puts them in OnVideoState)
//   apply()          re-applies the current profile (after a new offer/answer, the camera turning on, a flip)
//   (poor link = the call's own voice measure, ipopAudio.classifyQuality on the received audio: "poor" pauses my camera)
//   screenBitrate()  for webrtc-share.js: 2.5 Mbps, 1.2 Mbps on mobile data
(function () {
  // ---------- pure helpers (unit-tested in tests/webrtc-quality.test.cjs) ----------
  const LADDER = [
    { name: 'L0', height: 720, fps: 30, maxBitrate: 2500000 },
    { name: 'L1', height: 540, fps: 24, maxBitrate: 1200000 },
    { name: 'L2', height: 360, fps: 20, maxBitrate: 600000 },
    { name: 'L3', height: 270, fps: 15, maxBitrate: 300000 },
  ];
  const SHARE_FACE = { name: 'share', height: 270, fps: 15, maxBitrate: 250000 };
  const RULES = {
    sampleMs: 5000,
    warmupMs: 30000,   // the link's estimate is ignored while it ramps up after my camera starts (loss / round trip still count)
    downAt: 1.2,       // estimate under 1.2x the current step's cap ...
    upAt: 1.5,         // ... or over 1.5x the cap of the step above, for these many samples:
    downSamples: 2, upSamples: 3,
    maxLoss: 0.05, maxRtt: 0.4,
    grace: 3,          // samples after a step up in which the estimate may still be catching up with the new cap
    probe: 4, probeMax: 48,   // clean samples before trying one step up anyway (the cap holds the estimate down); doubles per failed try
    tryHeld: 60,       // a step up that falls back within 5 min counts as a failed try
    under: 0.9,        // an estimate under 0.9x the cap always steps down (just under it still gets the encoder ~the cap)
    fell: 0.8,         // between 0.9x and 1.2x the cap only an estimate FALLEN to 80% of its best steps down (held or noisy is not congestion)
  };
  const top = m => (m ? 1 : 0);

  /// Mobile data or Data Saver. Same rule as meeting-audio.js (Meeting settings quality), plus the Android app's own
  /// answer when it has one (iPopAndroid.isMetered: the WebView does not always report the network type).
  function metered(nav, native) {
    try { if (native && typeof native.isMetered === 'function') return !!native.isMetered(); } catch { }
    try {
      const c = nav && (nav.connection || nav.mozConnection || nav.webkitConnection);
      return !!c && (c.saveData === true || c.type === 'cellular');
    } catch { return false; }
  }

  /// The face video profile: the ladder step, or 270p/15/250 kbps while a screen is shared (mine or theirs).
  function cameraProfile({ sharing, level }) {
    return sharing ? SHARE_FACE : LADDER[Math.max(0, Math.min(LADDER.length - 1, level | 0))];
  }

  /// Sender parameters for the camera: one encoding capped, scaled down by the SHORT side of the track (a portrait
  /// 720x1280 phone camera is 720 "high" for the ladder, not 1280), never scaled up, balanced degradation.
  function cameraParams(params, profile, track, paused) {
    const enc = params && Array.isArray(params.encodings) && params.encodings.length ? params.encodings : [{}];
    const t = typeof track === 'number' ? { height: track } : track || {};
    const short = Math.min(t.width > 0 ? t.width : Infinity, t.height > 0 ? t.height : Infinity);
    const side = Number.isFinite(short) ? short : 720;
    const scale = side > profile.height ? Math.round(side / profile.height * 100) / 100 : 1;
    return {
      ...(params || {}), degradationPreference: 'balanced',
      encodings: enc.map(e => ({ ...e, active: !paused, maxBitrate: profile.maxBitrate, maxFramerate: profile.fps, scaleResolutionDownBy: scale })),
    };
  }

  /// One stats sample -> { aob, loss, rtt, counters }. aob = the selected pair's availableOutgoingBitrate (null where the
  /// browser has none: Firefox, Safari); loss = my video's link loss since the previous sample, (lost + retransmitted) /
  /// sent: packetsLost alone is net of the retransmissions (measured 2.6% on a link dropping 8%; with them 6%), and the
  /// RTCP fractionLost of one report covers ~20 packets at low rates (0 or 25%), so it is only the fallback;
  /// rtt = the pair's round trip, else the video's RTCP round trip. counters go back in as `prev` next time.
  /// trackId (the camera track): only that stream's loss counts, not a shared screen's (browsers without media-source
  /// stats, e.g. Firefox: every video stream).
  function linkSample(stats, prev, trackId) {
    let selectedId = null, pair = null, nominated = null, sent = 0, retx = 0, lost = 0, haveLost = false, frac = null, rtcpRtt = null;
    const sources = new Set(), mine = new Set();
    for (const s of stats) {
      if (s.type === 'transport' && s.selectedCandidatePairId) selectedId = s.selectedCandidatePairId;
      if (trackId && s.type === 'media-source' && s.kind === 'video' && s.trackIdentifier === trackId) sources.add(s.id);
    }
    const camera = s => !sources.size || sources.has(s.mediaSourceId);
    for (const s of stats) if (s.type === 'outbound-rtp' && s.kind === 'video' && camera(s)) mine.add(s.id);
    for (const s of stats) {
      if (s.type === 'candidate-pair') {
        if (selectedId && s.id === selectedId) pair = s;
        else if ((s.selected || (s.nominated && s.state === 'succeeded')) && !nominated) nominated = s;
      }
      if (s.type === 'outbound-rtp' && s.kind === 'video' && mine.has(s.id)) { sent += s.packetsSent || 0; retx += s.retransmittedPacketsSent || 0; }
      if (s.type === 'remote-inbound-rtp' && s.kind === 'video' && (!sources.size || mine.has(s.localId))) {
        if (typeof s.packetsLost === 'number') { lost += Math.max(0, s.packetsLost); haveLost = true; }
        if (typeof s.fractionLost === 'number') frac = Math.max(frac || 0, s.fractionLost);
        if (typeof s.roundTripTime === 'number') rtcpRtt = Math.max(rtcpRtt || 0, s.roundTripTime);
      }
    }
    pair = pair || nominated;
    const aob = pair && typeof pair.availableOutgoingBitrate === 'number' && pair.availableOutgoingBitrate > 0 ? pair.availableOutgoingBitrate : null;
    const rtt = pair && typeof pair.currentRoundTripTime === 'number' ? pair.currentRoundTripTime : rtcpRtt;
    let loss = null;
    if (haveLost && prev && sent >= prev.sent && sent - prev.sent > 0) {
      const dLost = Math.max(0, lost - prev.lost) + Math.max(0, retx - (prev.retx || 0));
      loss = Math.min(1, dLost / (sent - prev.sent));
    } else if (frac !== null && prev) loss = frac;
    return { aob, loss, rtt, counters: { sent, lost, retx } };
  }

  /// A fresh ladder: Wi-Fi starts at L0, mobile data at L2.
  function ladderStart(m) {
    return { level: m ? 2 : 0, down: 0, up: 0, clean: 0, grace: 0, probeEvery: RULES.probe, sinceUp: Infinity, ref: null };
  }

  /// The network changed under the call: onto mobile data = L2 (or lower if already there); onto Wi-Fi = L0, with the
  /// grace of a step up so the estimate can catch up with the new cap.
  function ladderMetered(st, m) {
    return m ? { ...st, level: Math.max(st.level, 2), down: 0, up: 0, clean: 0, ref: null }
      : { ...ladderStart(false), grace: RULES.grace, sinceUp: 0, probeEvery: st.probeEvery };
  }

  /// One 5 s sample -> the next ladder state. warm = still inside the 30 s after my camera started.
  /// Down: two samples of loss > 5%, round trip > 400 ms, or (after warm-up) an estimate under 0.9x my cap, or under
  /// 1.2x my cap and fallen to 80% of its best at this step; an estimate that is far too low jumps to the step it fits. Up: three samples with the estimate over 1.5x the cap of
  /// the step above, or (the cap may be what holds the estimate down) a run of clean samples = try one step up; the
  /// try falls back like any other step when loss / round trip / the estimate say no, and the next try waits twice as long.
  /// No estimate at all (Firefox / Safari): only loss and round trip ever step down.
  /// Measured (Chrome, PR-Q1): the estimate only moves when the encoder asks for more than it, so under a cap it stays
  /// where it was (390 kbps under a 300 kbps cap on a wide-open link; 1.22x the L1 cap after L2's probe). Hence the
  /// tries, a quicker next try when the estimate already covers the step above (only before any failed try), and
  /// "fallen" for the 0.9x-1.2x band. A step up that falls back within 5 min doubles the wait: a held or noisy estimate
  /// near a cap (2.4-3 Mbps at L0) must not flip 720p <-> 540p all call long (tests/webrtc-quality.test.cjs).
  /// (CPU limits are left to the browser's balanced degradation: qualityLimitationReason is not used at all.)
  function ladderNext(st, s, { metered: m, warm }) {
    const R = RULES, best = top(m), bottom = LADDER.length - 1, cap = i => LADDER[i].maxBitrate;
    const n = { ...st, sinceUp: st.sinceUp + 1, sinceDown: (st.sinceDown ?? Infinity) + 1 };
    if (n.level < best) n.level = best;
    const bad = (typeof s.loss === 'number' && s.loss > R.maxLoss) || (typeof s.rtt === 'number' && s.rtt > R.maxRtt);
    const trust = !warm && n.grace <= 0 && typeof s.aob === 'number';
    if (trust && (n.ref === null || s.aob > n.ref)) n.ref = s.aob;   // the best estimate seen at this step
    // A step up that made Chrome probe and find room (estimate >= 2x the new cap): the link is back, tries speed up again.
    if (typeof s.aob === 'number' && !warm && n.sinceUp <= R.tryHeld && s.aob >= 2 * cap(n.level)) n.probeEvery = R.probe;
    const narrow = trust && (s.aob < R.under * cap(n.level) || (s.aob < R.downAt * cap(n.level) && s.aob < R.fell * n.ref));
    if (n.grace > 0) n.grace--;
    n.down = bad || narrow ? n.down + 1 : 0;
    if (n.down >= R.downSamples && n.level < bottom) {
      let to = n.level + 1;
      if (narrow && !bad) while (to < bottom && s.aob < R.downAt * cap(to)) to++;
      // A second down right after the one that ended a try (the queue had not drained yet) keeps the doubled wait.
      const failedTry = n.sinceUp <= R.tryHeld, stillFalling = n.sinceDown <= R.grace + R.downSamples + 1;
      return { ...n, level: to, down: 0, up: 0, clean: 0, grace: 0, ref: null, sinceUp: Infinity, sinceDown: 0,
        probeEvery: failedTry ? Math.min(n.probeEvery * 2, R.probeMax) : stillFalling ? n.probeEvery : R.probe };
    }
    n.clean = !bad && !narrow && !warm ? n.clean + 1 : 0;
    // An estimate already wide enough counts during the grace too: a real climb is one step per 15 s.
    n.up = !warm && typeof s.aob === 'number' && !bad && n.level > best && s.aob > R.upAt * cap(n.level - 1) ? n.up + 1 : 0;
    // The estimate already covers the step above's cap (Chrome probed it when it got this cap): try after the grace.
    const covers = n.probeEvery === R.probe && trust && n.level > best && s.aob >= 2 * cap(n.level);   // not after a failed try: the backoff holds
    if (n.level > best && (n.up >= R.upSamples || n.clean >= (covers ? Math.min(R.grace, n.probeEvery) : n.probeEvery)))
      return { ...n, level: n.level - 1, down: 0, up: 0, clean: 0, grace: R.grace, sinceUp: 0, ref: null };
    return n;
  }

  const screenBitrateFor = m => (m ? 1200000 : 2500000);

  if (typeof module !== 'undefined' && typeof window === 'undefined') {
    module.exports = { LADDER, SHARE_FACE, RULES, metered, cameraProfile, cameraParams, linkSample, ladderStart, ladderMetered, ladderNext, screenBitrateFor };
    return;
  }

  // ---------- state ----------
  const video = () => window.ipopCallVideo;
  let low = false, poor = false, ladder = ladderStart(false), poorStreak = 0, goodStreak = 0, timer = null, applying = Promise.resolve();
  let lastAudio = null, lastLink = null, lastPc = null, camSince = null;

  const isMetered = () => metered(navigator, window.iPopAndroid);
  /// 1:1 video is switched on for the current call. Off: this file does nothing at all (no timer, no stats, no listener).
  const on = () => { const v = video(); return !!(v && v.state && v.state().enabled); };
  function flags() { return { lowData: low, videoPaused: poor }; }

  function apply() {
    const v = video();
    if (!v || !v.senders || !on()) return applying;
    applying = applying.then(async () => {
      const s = v.senders();
      if (s.camera && s.cameraTrack) {
        const set = (s.cameraTrack.getSettings && s.cameraTrack.getSettings()) || {};
        const profile = cameraProfile({ sharing: s.sharing, level: ladder.level });
        const tuned = cameraParams(s.camera.getParameters(), profile, set, poor);
        try { await s.camera.setParameters(tuned); }
        catch { try { delete tuned.degradationPreference; await s.camera.setParameters(tuned); } catch { } }
      }
      const share = window.ipopCallShare;
      if (s.screen && share && share.tune && v.screenTrack && v.screenTrack()) await share.tune(s.screen);
    }).catch(() => { });
    return applying;
  }

  function changed() {
    const v = video();
    if (v && v.refresh) v.refresh();   // reports the new flags and re-applies the profile (webrtc-video.js changed())
    else apply();
  }

  function recheckNetwork() {
    if (!on()) return;
    const now = isMetered();
    if (now !== low) { low = now; ladder = ladderMetered(ladder, low); changed(); }
  }

  /// Every 5 s while a call has video: the ladder step for my camera, and the poor-link pause.
  async function sample() {
    if (!on()) return;
    const v = video();
    const pc = v && v.peerConnection && v.peerConnection();
    recheckNetwork();
    if (pc !== lastPc) {   // a new call / connection starts clean
      lastPc = pc; lastAudio = lastLink = camSince = null; poorStreak = goodStreak = 0;
      const was = ladder.level;
      ladder = ladderStart(low);
      if (poor || was !== ladder.level) { poor = false; changed(); }
    }
    if (!pc || !pc.getStats) return;
    try {
      const stats = [];
      (await pc.getStats()).forEach(s => stats.push(s));
      // The ladder only moves while my camera is really sending its own profile (not paused, not beside a share);
      // the warm-up restarts each time it starts sending again.
      const s = v.senders ? v.senders() : {};
      const link = linkSample(stats, lastLink, s.cameraTrack && s.cameraTrack.id);
      lastLink = link.counters;
      const sending = !!(s.camera && s.cameraTrack && s.cameraTrack.readyState !== 'ended') && !poor;
      const now = Date.now();
      if (!sending) camSince = null;
      else if (camSince === null) camSince = now;
      if (sending && !s.sharing) {
        const was = ladder.level;
        ladder = ladderNext(ladder, link, { metered: low, warm: now - camSince < RULES.warmupMs });
        if (ladder.level !== was) apply();
      } else ladder = { ...ladder, down: 0, up: 0, clean: 0 };
      // Poor link: pause my camera (two poor samples), resume after three that are not poor.
      const q = voiceQuality(stats);
      if (q) {
        poorStreak = q === 'poor' ? poorStreak + 1 : 0;
        goodStreak = q === 'poor' ? 0 : goodStreak + 1;
        const p = poor ? goodStreak < 3 : poorStreak >= 2;
        // L4: paused for the voice. It comes back at L3 and climbs again (the link was just poor).
        if (p && !poor) ladder = { ...ladderStart(low), level: LADDER.length - 1 };
        if (p !== poor) { poor = p; changed(); }
      }
    } catch { }
  }

  /// The same measure as the call's "weak connection" note (webrtc-audio.js): loss / jitter / round trip of the voice.
  function voiceQuality(stats) {
    const a = window.ipopAudio;
    let inbound = null, rtt = null;
    for (const s of stats) {
      if (s.type === 'inbound-rtp' && s.kind === 'audio') inbound = s;
      if (s.type === 'candidate-pair' && s.nominated && s.state === 'succeeded' && typeof s.currentRoundTripTime === 'number') rtt = s.currentRoundTripTime;
    }
    if (!inbound || !a || !a.classifyQuality) return null;
    const prev = lastAudio;
    lastAudio = { lost: inbound.packetsLost || 0, recv: inbound.packetsReceived || 0 };
    if (!prev) return null;
    const lost = Math.max(0, lastAudio.lost - prev.lost), recv = Math.max(0, lastAudio.recv - prev.recv);
    return a.classifyQuality(lost + recv > 0 ? lost / (lost + recv) : 0, inbound.jitter || 0, rtt);
  }

  /// webrtc-video.js: a call's peer connection with video switched on. Starts the 5 s sampling and the network listener.
  function start() {
    if (timer || !on()) return;
    low = isMetered();
    ladder = ladderStart(low);
    timer = setInterval(sample, RULES.sampleMs);
    const c = navigator.connection;
    if (c && c.addEventListener) c.addEventListener('change', recheckNetwork);
  }

  /// webrtc-video.js: the call is over. Everything back to rest.
  function stop() {
    if (timer) { clearInterval(timer); timer = null; }
    const c = navigator.connection;
    if (c && c.removeEventListener) c.removeEventListener('change', recheckNetwork);
    low = poor = false;
    ladder = ladderStart(false);
    poorStreak = goodStreak = 0;
    lastAudio = lastLink = lastPc = camSince = null;
  }

  window.ipopCallQuality = {
    flags, apply, start, stop, sample, active: () => !!timer, screenBitrate: () => screenBitrateFor(low), recheck: recheckNetwork,
    level: () => ladder.level,   // diagnostics only (DevTools / call tests): the camera's ladder step, 0 = 720p
  };
})();
