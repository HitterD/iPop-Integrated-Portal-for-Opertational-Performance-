// webrtc-quality.js: adaptive video quality for 1:1 calls (mockup call-video-share 11, architecture.md section 5).
// The voice always comes first: on mobile data the face video drops to a low profile ("Low data" chip, no switch to find),
// while a screen is shared the face drops further, a tight link (getStats qualityLimitationReason / round trip) drops one
// more step, and a poor link pauses my camera ("Video paused") so the two of you can still hear each other.
// Everything is sender.setParameters on the camera / screen slots of webrtc-video.js: no renegotiation, no new track.
//   flags()          { lowData, videoPaused } for the call screen (webrtc-video.js puts them in OnVideoState)
//   apply()          re-applies the current profile (after a new offer/answer, the camera turning on, a flip)
//   (poor link = the call's own voice measure, ipopAudio.classifyQuality on the received audio: "poor" pauses my camera)
//   screenBitrate()  for webrtc-share.js: 2.5 Mbps, 1.2 Mbps on mobile data
(function () {
  // ---------- pure helpers (unit-tested in tests/webrtc-quality.test.cjs) ----------
  const PROFILES = [
    { name: 'wifi', height: 720, fps: 30, maxBitrate: 1200000 },
    { name: 'cell', height: 360, fps: 15, maxBitrate: 300000 },
    { name: 'share', height: 180, fps: 15, maxBitrate: 150000 },
  ];

  /// Mobile data or Data Saver. Same rule as meeting-audio.js (Meeting settings quality), plus the Android app's own
  /// answer when it has one (iPopAndroid.isMetered: the WebView does not always report the network type).
  function metered(nav, native) {
    try { if (native && typeof native.isMetered === 'function') return !!native.isMetered(); } catch { }
    try {
      const c = nav && (nav.connection || nav.mozConnection || nav.webkitConnection);
      return !!c && (c.saveData === true || c.type === 'cellular');
    } catch { return false; }
  }

  /// The face video profile: Wi-Fi 720p/30, mobile data 360p/15, a screen being shared 180p/15; a tight link one step lower.
  function cameraProfile({ metered: m, sharing, limited }) {
    let i = sharing ? 2 : m ? 1 : 0;
    if (limited) i = Math.min(2, i + 1);
    return PROFILES[i];
  }

  /// Sender parameters for the camera: one encoding capped, scaled down from the captured height, balanced degradation.
  function cameraParams(params, profile, trackHeight, paused) {
    const enc = params && Array.isArray(params.encodings) && params.encodings.length ? params.encodings : [{}];
    const scale = trackHeight > profile.height ? Math.round(trackHeight / profile.height * 100) / 100 : 1;
    return {
      ...(params || {}), degradationPreference: 'balanced',
      encodings: enc.map(e => ({ ...e, active: !paused, maxBitrate: profile.maxBitrate, maxFramerate: profile.fps, scaleResolutionDownBy: scale })),
    };
  }

  /// One stats sample -> is the link tight? CPU or bandwidth limiting my video, or a round trip over 300 ms.
  function limitedBy(stats) {
    let limited = false;
    for (const s of stats) {
      if (s.type === 'outbound-rtp' && s.kind === 'video' && (s.qualityLimitationReason === 'bandwidth' || s.qualityLimitationReason === 'cpu')) limited = true;
      if (s.type === 'candidate-pair' && s.nominated && s.state === 'succeeded' && typeof s.currentRoundTripTime === 'number' && s.currentRoundTripTime > 0.3) limited = true;
    }
    return limited;
  }

  const screenBitrateFor = m => (m ? 1200000 : 2500000);

  if (typeof module !== 'undefined' && typeof window === 'undefined') {
    module.exports = { PROFILES, metered, cameraProfile, cameraParams, limitedBy, screenBitrateFor };
    return;
  }

  // ---------- state ----------
  const video = () => window.ipopCallVideo;
  let low = false, poor = false, limited = false, tightStreak = 0, okStreak = 0, poorStreak = 0, goodStreak = 0, timer = null, applying = Promise.resolve();
  let lastAudio = null, lastPc = null;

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
        const h = (s.cameraTrack.getSettings && s.cameraTrack.getSettings().height) || 720;
        const profile = cameraProfile({ metered: low, sharing: s.sharing, limited });
        const tuned = cameraParams(s.camera.getParameters(), profile, h, poor);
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
    if (now !== low) { low = now; changed(); }
  }

  /// Every 5 s while a call has video: two tight samples in a row step down, three clear ones step back up.
  async function sample() {
    if (!on()) return;
    const v = video();
    const pc = v && v.peerConnection && v.peerConnection();
    recheckNetwork();
    if (pc !== lastPc) {   // a new call / connection starts clean
      lastPc = pc; lastAudio = null; tightStreak = okStreak = poorStreak = goodStreak = 0;
      if (limited || poor) { limited = false; poor = false; changed(); }
    }
    if (!pc || !pc.getStats) return;
    try {
      const stats = [];
      (await pc.getStats()).forEach(s => stats.push(s));
      const tight = limitedBy(stats);
      tightStreak = tight ? tightStreak + 1 : 0;
      okStreak = tight ? 0 : okStreak + 1;
      const next = limited ? okStreak < 3 : tightStreak >= 2;
      if (next !== limited) { limited = next; apply(); }
      // Poor link: pause my camera (two poor samples), resume after three that are not poor.
      const q = voiceQuality(stats);
      if (q) {
        poorStreak = q === 'poor' ? poorStreak + 1 : 0;
        goodStreak = q === 'poor' ? 0 : goodStreak + 1;
        const p = poor ? goodStreak < 3 : poorStreak >= 2;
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
    timer = setInterval(sample, 5000);
    const c = navigator.connection;
    if (c && c.addEventListener) c.addEventListener('change', recheckNetwork);
  }

  /// webrtc-video.js: the call is over. Everything back to rest.
  function stop() {
    if (timer) { clearInterval(timer); timer = null; }
    const c = navigator.connection;
    if (c && c.removeEventListener) c.removeEventListener('change', recheckNetwork);
    low = poor = limited = false;
    tightStreak = okStreak = poorStreak = goodStreak = 0;
    lastAudio = null; lastPc = null;
  }

  window.ipopCallQuality = { flags, apply, start, stop, sample, active: () => !!timer, screenBitrate: () => screenBitrateFor(low), recheck: recheckNetwork };
})();
