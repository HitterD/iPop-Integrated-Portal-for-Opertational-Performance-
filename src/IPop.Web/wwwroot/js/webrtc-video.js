// webrtc-video.js: camera (and later screen share) for 1:1 calls, on the same peer connection as the audio.
// webrtc-audio.js owns the RTCPeerConnection and calls the hooks below; .NET drives this file through
// window.ipopCallVideo and hears back through the call's DotNetObjectReference:
//   OnVideoState({ canVideo, cameraOn, sharing, peerCameraOn, peerSharing, facing })
//   OnVideoSignal(callId, payload)   our {cam, screen} for the other side, relayed as hub signal "media"
//
// The first offer is audio only. An iPop from before the ontrack kind filter (#136) plays the LAST track it receives
// on its audio element, so a video m-line would silence the call for it. So the answerer says it can do video with a
// "media" signal {"cap":true} once its connection is negotiated (an old iPop never sends it, and ignores it: its peer
// connection already exists by then), and only then does the offerer add the two video transceivers (camera, screen)
// and offer ONCE more on the same connection. Only the offerer adds video, so the only possible collision is with an
// ICE restart offer from the other side (webrtc-audio.js: either side may restart ICE; both roll back and answer).
// If that throws our video offer away, the slots are still there without a mid and are offered again once the
// connection is stable. Turning the camera on or off is sender.replaceTrack(). A peer that answers them recvonly
// (video off there): canVideo false.
// Remote video plays in <video muted data-call-video="remote-camera">; the call's sound stays on #ipop-remote-audio.
//
// ON BY DEFAULT, with a server kill switch: Calls:Video:Enabled from /api/calls/config (configure()). Until that
// config arrives, or while the server says false, or with localStorage['ipop.call.video'] = '0' (a user / QA
// opt-out), no video transceiver is created or accepted, no "media" signal is sent and the call UI shows no camera.
// Read when each call's peer connection is built, so a switch never cuts a running call.
(function () {
  // ---------- pure helpers (unit-tested in tests/webrtc-video.test.cjs) ----------

  /// The mids of the video m-lines in SDP order: [camera, screen]. Both sides read the same SDP, so they agree.
  function videoMids(sdp) {
    const mids = [];
    let video = false;
    for (const line of String(sdp || '').split(/\r?\n/)) {
      if (line.startsWith('m=')) video = line.startsWith('m=video');
      else if (video && line.startsWith('a=mid:')) { mids.push(line.slice(6).trim()); video = false; }
    }
    return mids;
  }

  /// The camera and screen transceivers of a negotiated connection, picked by the mids above.
  function pickSlots(transceivers, mids) {
    const byMid = mid => transceivers.find(t => t.mid === mid && t.currentDirection !== 'stopped') || null;
    return { camera: mids[0] !== undefined ? byMid(mids[0]) : null, screen: mids[1] !== undefined ? byMid(mids[1]) : null };
  }

  /// Both sides can send and receive camera video: the peer runs this version too.
  /// An older iPop answers recvonly (we see sendonly) or never offers video at all (no slot).
  function peerCanVideo(slots) {
    return !!slots.camera && slots.camera.currentDirection === 'sendrecv';
  }

  /// The "media" signal: two booleans, nothing else (no names, no ids). Junk reads as "nothing on".
  /// The answerer's "I can do video" ({"cap":true}): the offerer adds the video slots and offers once more.
  function isCap(payload) {
    try { const o = typeof payload === 'string' ? JSON.parse(payload) : payload; return o?.cap === true; } catch { return false; }
  }

  function parseMedia(payload) {
    try {
      const o = typeof payload === 'string' ? JSON.parse(payload) : payload;
      return { cam: o?.cam === true, screen: o?.screen === true, paused: o?.paused === true, over: o?.over === true };
    } catch { return { cam: false, screen: false, paused: false, over: false }; }
  }

  /// One screen at a time: the other side just started sharing while I share -> mine stops (the last one to start wins).
  /// race = both started within a few seconds of each other: then the side that wins ties keeps sharing (the other one
  /// stops), so exactly one screen stays and only the side that stopped is told. over = they started while they already
  /// saw MY screen (a replace, not a race): mine stops even inside the race window. Without it, a share started 1-3 s after
  /// seeing the other's left both sharing (the starter never yields to a screen it saw first). Old clients send no over.
  function shareYields(peerWasSharing, peerSharesNow, iShare, race, winsTies, over = false) {
    if (!iShare || !peerSharesNow || peerWasSharing) return false;
    if (over) return true;
    return !(race && winsTies);
  }

  /// The iPop Android app 2.2.0+ (iPopAndroid.supportsVideo). An older app has no such method: video stays off there
  /// (its ongoing-call service cannot hold the camera in the background).
  function nativeVideo(bridge) {
    try { return !!bridge && typeof bridge.supportsVideo === 'function' && bridge.supportsVideo() === true; } catch { return false; }
  }

  /// Video for this client: the server allows it (Calls:Video:Enabled; null = config not loaded yet = off), no opt-out
  /// (localStorage 'ipop.call.video' = '0'), and in the Android app only from 2.2.0.
  function allowed(server, stored, bridge) {
    return server === true && stored !== '0' && (!bridge || nativeVideo(bridge));
  }

  /// Flip: the next camera in the list (wraps), or null when there is nothing to flip to.
  function nextCameraId(cameras, currentId) {
    if (!Array.isArray(cameras) || cameras.length < 2) return null;
    const i = cameras.findIndex(c => c.deviceId === currentId);
    return cameras[(i + 1) % cameras.length].deviceId;
  }

  /// native: the iPop Android app, where the camera is an app permission (Android Settings), not a site setting.
  function cameraError(err, native) {
    switch (err && err.name) {
      case 'NotAllowedError':
      case 'SecurityError':
        return { code: 'denied', message: native
          ? 'iPop is not allowed to use the camera. Open Android Settings > Apps > iPop > Permissions > Camera, allow it, then try again.'
          : 'Camera permission was denied. Allow the camera for this site, then try again.' };
      case 'NotFoundError':
      case 'OverconstrainedError':
        return { code: 'no-device', message: 'No camera found on this device.' };
      case 'NotReadableError':
        return { code: 'busy', message: 'The camera is being used by another app. Close that app, then try again.' };
      default:
        return { code: 'error', message: 'Couldn\'t open the camera: ' + ((err && err.message) || 'unknown error') };
    }
  }

  if (typeof module !== 'undefined' && typeof window === 'undefined') {
    module.exports = { videoMids, pickSlots, peerCanVideo, parseMedia, isCap, nextCameraId, cameraError, shareYields, nativeVideo, allowed };
    return;
  }

  const FLAG = 'ipop.call.video';
  let server = null;   // Calls:Video:Enabled from /api/calls/config; null until it is loaded (= off)
  /// .NET hands over the call config's videoEnabled on every (re)load; anything but false (an older API) allows video.
  function configure(videoEnabled) { server = videoEnabled !== false; }
  /// Video for 1:1 calls is on in this browser (read when a call's peer connection is built).
  function enabled() {
    let stored = null;
    try { stored = window.localStorage.getItem(FLAG); } catch { }
    return allowed(server, stored, window.iPopAndroid);
  }

  /// The Android app keeps the camera through a camera-type call service only while the camera is on.
  let nativeCam = false;
  function tellNative() {
    const on = !!camera;
    if (on === nativeCam) return;
    nativeCam = on;
    const b = window.iPopAndroid;
    try { if (b) { if (on && typeof b.cameraStarted === 'function') b.cameraStarted(); else if (!on && typeof b.cameraStopped === 'function') b.cameraStopped(); } } catch { }
  }

  // ---------- state ----------
  let flagOn = false;            // enabled() when this call's peer connection was built
  let pc = null;
  let callId = null;
  let notifyFn = null;
  let slots = { camera: null, screen: null };
  let canVideo = false;
  let sentFor = null;          // the peer connection we already told our media state to
  let camera = null;           // local camera MediaStreamTrack
  let facing = 'user';
  let chosen = null;           // camera picked in Meeting settings (device id), used whenever the camera opens
  let cameraCount = 0;         // cameras on this device, known once the camera permission was given
  let screen = null;           // local screen-share track (webrtc-share.js opens it; it rides the second video slot)
  let shareEpoch = 0;          // bumped when a share must not start any more (call over, Add person, the other side shares)
  let shareOver = false;       // my current share started while theirs was showing (sent as "over": a replace, not a race)
  let shareSince = 0;          // when my current share started (a "race" with the other side's share = within RACE_MS)
  let winsTies = false;        // set by .NET per call: the smaller user id keeps sharing when both start at once
  const RACE_MS = 3000;
  // Bumped by every camera request and by the end of the call: a camera prompt that resolves after the call
  // ended, or after a newer on/off, is stopped instead of being left on.
  let generation = 0;
  const peer = { cam: false, screen: false, paused: false };   // paused: their poor link paused their camera
  let toldPaused = false;
  let offerer = false;         // this side made the connection's offer: it adds the video slots once the answerer can
  let offerFn = null;          // webrtc-audio.js: one more offer on this connection (false when it is not stable)
  let wantsVideo = false;      // the answerer said {"cap":true}; the slots are added at the next stable moment
  let capSent = null;          // the connection we already said {"cap":true} on
  // Remote video per receiving transceiver: the callee's ontrack fires before the slots are known.
  let remote = new Map();

  const notify = (method, ...args) => { if (notifyFn) notifyFn(method, ...args); };

  function report() {
    notify('OnVideoState', {
      enabled: flagOn, canVideo, cameraOn: !!camera, sharing: !!screen,
      peerCameraOn: canVideo && peer.cam, peerSharing: canVideo && peer.screen, facing, cameras: cameraCount,
      ...quality(), peerVideoPaused: canVideo && peer.cam && peer.paused,
    });
  }

  /// Low data / Video paused from webrtc-quality.js (absent = neither).
  function quality() {
    const q = window.ipopCallQuality;
    return q && q.flags ? q.flags() : { lowData: false, videoPaused: false };
  }

  function tell() {
    // paused: my camera is paused for a poor link, so the other side says "Video paused" instead of showing a frozen picture.
    toldPaused = !!quality().videoPaused;
    const m = { cam: !!camera, screen: !!screen, paused: toldPaused };
    if (screen && shareOver) m.over = true;   // I started this share while theirs was on screen: it replaces theirs
    if (callId && canVideo) notify('OnVideoSignal', callId, JSON.stringify(m));
  }

  // ---------- painting: any <video data-call-video="local-camera|remote-camera"> shows its stream ----------
  // The call window hands over its stage element after each render (watch); a re-render inside it repaints.
  let observer = null;
  let stage = null;
  function streams() {
    return {
      'local-camera': camera ? new MediaStream([camera]) : null,
      'remote-camera': canVideo && peer.cam && slots.camera ? remote.get(slots.camera) || null : null,
      'remote-screen': canVideo && peer.screen && slots.screen ? remote.get(slots.screen) || null : null,
    };
  }
  function paint() {
    const now = streams();
    (stage || document).querySelectorAll('video[data-call-video]').forEach(el => {
      const key = el.dataset.callVideo;
      if (!(key in now)) return;
      el.muted = true;   // never a second audio path: the call's sound is #ipop-remote-audio
      el.playsInline = true;
      const want = now[key];
      const wantId = want ? want.getVideoTracks().map(t => t.id).join() : '';
      if ((el.dataset.trackId || '') === wantId) return;
      el.dataset.trackId = wantId;
      el.srcObject = want;
      if (want) el.play().catch(() => { });
    });
  }

  /// The call window's video stage (null = gone): observed on its own, never the whole page.
  function watch(el) {
    if (observer) { observer.disconnect(); observer = null; }
    stage = el || null;
    if (stage && typeof MutationObserver !== 'undefined') {
      observer = new MutationObserver(() => paint());
      observer.observe(stage, { childList: true, subtree: true });
    }
    paint();
  }

  function changed() {
    report(); paint(); tellNative();
    if (canVideo && !!quality().videoPaused !== toldPaused) tell();   // Video paused started / ended: tell the other side
    const q = window.ipopCallQuality;
    if (q && q.apply) q.apply();   // camera on/off, a share starting or ending: the face profile follows
    if (floating && window.ipopMeetingFloat) window.ipopMeetingFloat.refresh();   // a track came or went under the minimized window
  }

  async function attachLocal() {
    if (slots.camera) { try { await slots.camera.sender.replaceTrack(camera); } catch (e) { console.warn('[IPop Video] camera attach failed', e); } }
    await attachScreen();
    const q = window.ipopCallQuality;
    if (q && q.apply) await q.apply();   // a new camera track starts at the browser's defaults
  }

  async function attachScreen() {
    if (!slots.screen) return;
    try { await slots.screen.sender.replaceTrack(screen); } catch (e) { console.warn('[IPop Video] screen attach failed', e); }
    const share = window.ipopCallShare;
    if (screen && share && share.tune) await share.tune(slots.screen.sender);   // text stays sharp: resolution over frame rate
  }

  // ---------- hooks called by webrtc-audio.js ----------

  /// A new peer connection for this call. Its first offer is audio only (see the top of this file).
  function onPeer(connection, id, isCaller, notifier, offer) {
    pc = connection; callId = id; notifyFn = notifier || notifyFn;
    flagOn = enabled();
    canVideo = false; sentFor = null; peer.cam = false; peer.screen = false; peer.paused = false; remote = new Map();
    offerer = !!isCaller; offerFn = offer || null; wantsVideo = false; capSent = null;
    const q = window.ipopCallQuality;
    if (flagOn && q && q.start) q.start();   // adaptive quality only runs for calls with video switched on
    slots = { camera: null, screen: null };
    changed();
  }

  /// Offerer: the answerer can do video -> the two video transceivers (camera, screen) and one more offer.
  function addVideo() {
    if (!wantsVideo || !flagOn || !pc || !offerer || slots.camera || !pc.addTransceiver || !offerFn) return;
    if (pc.signalingState && pc.signalingState !== 'stable') return;   // an offer is in flight: onNegotiated retries
    wantsVideo = false;
    slots.camera = pc.addTransceiver('video', { direction: 'sendrecv' });
    slots.screen = pc.addTransceiver('video', { direction: 'sendrecv' });
    if (camera || screen) attachLocal();
    offerFn(pc);
  }

  /// Callee side, after setRemoteDescription(offer) and before createAnswer: take the offered video slots
  /// as sendrecv. A later offer (ICE restart) finds them already set up.
  async function onRemoteOffer(connection) {
    if (connection !== pc || !flagOn) return;   // off: the offered video stays recvonly, so the caller sees no video either
    slots = pickSlots(pc.getTransceivers(), videoMids(pc.remoteDescription && pc.remoteDescription.sdp));
    for (const t of [slots.camera, slots.screen]) if (t && t.direction !== 'sendrecv') t.direction = 'sendrecv';
    if (camera || screen) await attachLocal();
  }

  /// Offer/answer finished (either side): can the peer do video? Tell it our state once per connection.
  function onNegotiated(connection) {
    if (connection !== pc || !flagOn) return;
    const desc = pc.currentLocalDescription || pc.localDescription;
    const picked = pickSlots(pc.getTransceivers(), videoMids(desc && desc.sdp));
    if (picked.camera) slots = picked;
    const was = canVideo;
    canVideo = peerCanVideo(slots);
    if (canVideo && sentFor !== pc) { sentFor = pc; tell(); }
    // Answerer of an audio-only offer: say we can do video (an old iPop never says it, so it never gets a video m-line).
    if (!offerer && !picked.camera && capSent !== pc && callId) { capSent = pc; notify('OnVideoSignal', callId, '{"cap":true}'); }
    // Our video offer was rolled back (both sides offered at once: an ICE restart from the other side won): the slots
    // exist but were never negotiated. Offer them again, once stable; a negotiated slot has a mid, so this stops there.
    // Decided before addVideo(): a fresh addVideo() offer is still "stable" until its local description is set.
    const lost = offerer && !!slots.camera && !slots.camera.mid && !!offerFn && (!pc.signalingState || pc.signalingState === 'stable');
    addVideo();
    if (lost) offerFn(pc);
    // A new offer/answer may reset sender parameters: tune the screen and the camera again.
    const share = window.ipopCallShare;
    if (screen && slots.screen && share && share.tune) share.tune(slots.screen.sender);
    const q = window.ipopCallQuality;
    if (q && q.apply) q.apply();
    if (was !== canVideo) changed();
  }

  /// ontrack for a video receiver (webrtc-audio.js never puts these on the audio element).
  function onTrack(event, connection) {
    if (connection !== pc) return;
    if (!event.transceiver) return;
    remote.set(event.transceiver, (event.streams && event.streams[0]) || new MediaStream([event.track]));
    paint();
    if (floating && window.ipopMeetingFloat) window.ipopMeetingFloat.refresh();
  }

  /// The call's media is closing. keep = the same call carries on (rejoin, ICE rebuild, 1:1 -> LiveKit upgrade):
  /// the camera stays open to be put on the next connection. Otherwise it is stopped.
  function onEnd(keep) {
    pc = null; slots = { camera: null, screen: null }; canVideo = false; sentFor = null;
    peer.cam = false; peer.screen = false; peer.paused = false; remote = new Map();
    if (!keep) {
      generation++;
      stopCamera();
      stopScreen();
      callId = null;
      const q = window.ipopCallQuality;
      if (q && q.stop) q.stop();
    }
    changed();
  }

  // ---------- API for .NET ----------

  function stopScreen() {
    shareEpoch++;
    if (screen) { try { screen.stop(); } catch { } }
    screen = null; shareOver = false;   // a finished share is never a "replace" again
  }

  function stopCamera() {
    if (camera) { try { camera.stop(); } catch { } }
    camera = null;
  }

  async function openCamera(constraints) {
    const stream = await navigator.mediaDevices.getUserMedia({ audio: false, video: constraints });
    return stream.getVideoTracks()[0];
  }

  function cameraConstraints(deviceId) {
    const base = { width: { ideal: 1280 }, height: { ideal: 720 }, frameRate: { ideal: 30, max: 30 } };
    if (deviceId) return { ...base, deviceId: { exact: deviceId } };
    // A picked camera is "ideal", not "exact": one that went away must not make the next turn-on fail.
    return chosen ? { ...base, deviceId: { ideal: chosen } } : { ...base, facingMode: facing };
  }

  /// Camera on/off. { ok, code?, message? }; the state comes back through OnVideoState either way.
  async function setCamera(on) {
    const mine = ++generation;
    if (!on) {
      stopCamera();
      if (slots.camera) { try { await slots.camera.sender.replaceTrack(null); } catch { } }
      tell(); changed();
      return { ok: true };
    }
    if (!flagOn) return { ok: false, code: 'disabled', message: null };
    if (!canVideo) return { ok: false, code: 'unsupported', message: 'This person needs to update iPop.' };
    if (camera) return { ok: true };
    if (!navigator.mediaDevices || !navigator.mediaDevices.getUserMedia) return { ok: false, code: 'unsupported', message: 'This browser can\'t use the camera.' };
    let track;
    try { track = await openCamera(cameraConstraints(null)); }
    catch (e) { return { ok: false, ...cameraError(e, !!window.iPopAndroid) }; }
    if (mine !== generation || !canVideo) {   // turned off, flipped or hung up while the prompt was open
      track.stop();
      return { ok: false, code: 'ended', message: null };
    }
    track.contentHint = 'motion';
    camera = track;
    track.addEventListener('ended', () => { if (camera === track) { camera = null; tell(); changed(); } });
    await attachLocal();
    tell(); changed();
    countCameras();
    const dev = window.ipopCallVideoDevices;
    if (dev && dev.speakerForVideo) { try { dev.speakerForVideo(callId); } catch { } }   // phone: video calls play on the loudspeaker
    return { ok: true };
  }

  async function countCameras() {
    try {
      const n = new Set((await navigator.mediaDevices.enumerateDevices()).filter(d => d.kind === 'videoinput' && d.deviceId).map(d => d.deviceId)).size;
      if (n !== cameraCount) { cameraCount = n; report(); }
    } catch { }
  }

  /// Front/back on a phone, the next camera elsewhere. { ok, facing }.
  async function flipCamera() {
    if (!camera) return { ok: false };
    const current = camera.getSettings ? camera.getSettings() : {};
    if (current.facingMode === 'user' || current.facingMode === 'environment') {
      facing = current.facingMode === 'user' ? 'environment' : 'user';
      chosen = null;
      return swapCamera(cameraConstraints(null));
    }
    let list = [];
    try { list = (await navigator.mediaDevices.enumerateDevices()).filter(d => d.kind === 'videoinput'); } catch { }
    const next = nextCameraId(list, current.deviceId);
    if (!next || !camera) return { ok: false };
    chosen = next;
    return swapCamera(cameraConstraints(next));
  }

  /// Meeting settings -> Camera: use this camera now (camera on) or the next time it turns on (camera off).
  async function selectCamera(id) {
    if (!id) return { ok: false };
    chosen = id;
    if (!camera) { changed(); return { ok: true }; }
    return swapCamera(cameraConstraints(id));
  }

  /// The camera track is replaced in place (no renegotiation): the old one stops first, phones refuse a second open camera.
  async function swapCamera(constraints) {
    const mine = ++generation;
    const old = camera;
    old.stop();
    let track;
    try { track = await openCamera(constraints); }
    catch {
      if (camera === old) {
        camera = null;
        if (slots.camera) { try { await slots.camera.sender.replaceTrack(null); } catch { } }   // never leave the stopped track on the sender
        tell(); changed();
      }
      return { ok: false };
    }
    if (mine !== generation || camera !== old) { track.stop(); return { ok: false }; }
    track.contentHint = 'motion';
    camera = track;
    track.addEventListener('ended', () => { if (camera === track) { camera = null; tell(); changed(); } });
    await attachLocal();
    const s = track.getSettings ? track.getSettings() : {};
    if (s.facingMode === 'user' || s.facingMode === 'environment') facing = s.facingMode;
    changed();
    return { ok: true, facing };
  }

  /// The other side's {cam, screen}, relayed by .NET from the hub.
  function peerMedia(id, payload) {
    if (!callId || id !== callId) return;
    if (isCap(payload)) { wantsVideo = true; addVideo(); return; }
    const m = parseMedia(payload);
    const replaced = shareYields(peer.screen, m.screen, !!screen, Date.now() - shareSince < RACE_MS, winsTies, m.over);
    peer.cam = m.cam; peer.screen = m.screen; peer.paused = m.paused;
    if (replaced) {   // one screen at a time: the one who started last is shown, my share stops
      stopScreen();
      if (slots.screen) slots.screen.sender.replaceTrack(null).catch(() => { });
      tell();
      notify('OnShareReplaced');
    }
    changed();
  }

  /// Add person: the call moves to LiveKit audio. Video stops for good on this call.
  function stopAll() {
    const was = !!camera || !!screen;
    generation++;
    stopCamera();
    stopScreen();
    changed();
    return was;
  }

  function state() {
    return { enabled: flagOn, canVideo, cameraOn: !!camera, sharing: !!screen, peerCameraOn: canVideo && peer.cam, peerSharing: canVideo && peer.screen, facing, cameras: cameraCount, peerVideoPaused: canVideo && peer.cam && peer.paused };
  }

  // ---------- for webrtc-share.js ----------
  /// Put a screen track on the second video slot (no renegotiation) and tell the other side.
  async function setScreen(track) {
    if (screen && screen !== track) { try { screen.stop(); } catch { } }
    screen = track;
    shareSince = Date.now();
    shareOver = !!peer.screen;
    await attachScreen();
    tell(); changed();
  }
  /// The share ended (Stop, the browser's own "Stop sharing" bar): only the given track, if one is passed.
  async function clearScreen(track) {
    if (track && screen !== track) return;
    stopScreen();
    if (slots.screen) { try { await slots.screen.sender.replaceTrack(null); } catch { } }
    tell(); changed();
  }

  // ---------- for the minimized call window (meeting-float.js) and webrtc-quality.js ----------
  // A track-like adapter per remote stream: meeting-float.js compares tracks by identity and calls attach/detach.
  const adapters = new WeakMap();
  function adapter(stream) {
    if (!stream) return null;
    let a = adapters.get(stream);
    if (!a) {
      a = { attach(el) { el.muted = true; el.playsInline = true; el.srcObject = stream; el.play && el.play().catch(() => { }); }, detach(el) { if (el.srcObject === stream) el.srcObject = null; } };
      adapters.set(stream, a);
    }
    return a;
  }
  /// source: 'screen' (their shared screen) or 'camera' (their camera); null when it is not on.
  function floatTrack(source) {
    const now = streams();
    return adapter(source === 'screen' ? now['remote-screen'] : source === 'camera' ? now['remote-camera'] : null);
  }
  /// The minimized 1:1 call window borrows meeting-float.js: its video comes from here while it is up.
  let floating = false;
  let floatPrev = null;   // the source meeting-float.js had before (given back when the call window closes)
  function useFloat(on) {
    const f = window.ipopMeetingFloat;
    if (!f || !f.setTrackSource || !!on === floating) { floating = !!on; return; }
    floating = !!on;
    if (floating) floatPrev = f.setTrackSource((identity, source) => floatTrack(source));
    else { f.setTrackSource(floatPrev); floatPrev = null; }
  }

  const senders = () => ({ camera: slots.camera ? slots.camera.sender : null, screen: slots.screen ? slots.screen.sender : null, cameraTrack: camera, sharing: !!screen || (canVideo && peer.screen) });

  const localTrack = () => camera;
  const chosenCamera = () => chosen;
  window.ipopCallVideo = { configure, floatTrack, useFloat, senders, peerConnection: () => (flagOn ? pc : null), refresh: changed, setShareRank: w => { winsTies = !!w; }, setScreen, clearScreen, screenTrack: () => screen, shareEpoch: () => shareEpoch, enabled, onPeer, onRemoteOffer, onNegotiated, onTrack, onEnd, setCamera, flipCamera, selectCamera, peerMedia, stopAll, state, paint, watch, localTrack, chosenCamera };
})();
