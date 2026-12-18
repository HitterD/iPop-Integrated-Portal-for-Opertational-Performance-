// webrtc-video-devices.js: the camera list + preview of Meeting settings in a 1:1 call, and "video calls play on the
// loudspeaker" for the native Android app. The camera itself lives in webrtc-video.js (window.ipopCallVideo).
//   list()            -> [{ id, label, facing, on }] cameras to pick from (ids/labels appear after camera permission)
//   preview(elementId) shows the live camera in the settings preview (the same track the call sends: no extra capture)
//   speakerForVideo()  native app only: earpiece -> loudspeaker when the camera turns on; a headset/Bluetooth stays
(function () {
  /// "user" / "environment" from the browser's facingMode or the device label; '' when unknown.
  function facingOf(device) {
    if (['user', 'environment'].includes(device && device.facingMode)) return device.facingMode;
    const label = (device && device.label) || '';
    if (/\b(front|user)\b/i.test(label)) return 'user';
    if (/\b(back|rear|environment)\b/i.test(label)) return 'environment';
    return '';
  }

  /// The route to move to when the camera turns on: the loudspeaker, only while the call plays on the earpiece.
  /// Bluetooth or a wired headset in use = null (the person chose private sound); unknown active route = null.
  function speakerRoute(routes) {
    if (!Array.isArray(routes)) return null;
    const active = routes.find(r => r && r.active);
    if (!active || active.type !== 'earpiece') return null;
    const speaker = routes.find(r => r && r.type === 'speaker');
    return speaker ? speaker.id : null;
  }

  if (typeof module !== 'undefined' && typeof window === 'undefined') {
    module.exports = { facingOf, speakerRoute };
    return;
  }

  const video = () => window.ipopCallVideo;

  async function list() {
    try {
      const v = video();
      const track = v && v.localTrack();
      const now = (track && track.getSettings && track.getSettings().deviceId) || (v && v.chosenCamera()) || '';
      const seen = new Set();
      return (await navigator.mediaDevices.enumerateDevices())
        .filter(d => d.kind === 'videoinput' && d.deviceId && !seen.has(d.deviceId) && seen.add(d.deviceId))
        .map(d => ({ id: d.deviceId, label: d.label || '', facing: facingOf(d), on: d.deviceId === now }));
    } catch { return []; }
  }

  function preview(id) {
    const el = document.getElementById(id);
    const track = video() && video().localTrack();
    if (!el) return false;
    if (!track) { el.srcObject = null; return false; }
    if (!el.srcObject || el.srcObject.getVideoTracks()[0] !== track) el.srcObject = new MediaStream([track]);
    el.muted = true;
    el.play && el.play().catch(() => { });
    return true;
  }

  /// Not remembered as the person's choice (that stays what they picked by hand in the Audio menu). At most once per call,
  /// and never over a route the person picked by hand in this call (turning the camera off and on must not undo it).
  let movedFor = null;
  function speakerForVideo(callId) {
    if (callId && movedFor === callId) return false;
    const r = window.ipopAudioRoute;
    if (!r || !r.supported || !r.supported()) return false;
    const d = window.ipopCallDevices;
    if (d && d.routePicked && d.routePicked()) return false;
    const id = speakerRoute(r.list());
    if (!id || !r.set(id)) return false;
    movedFor = callId || null;
    return true;
  }

  window.ipopCallVideoDevices = { list, preview, speakerForVideo, facingOf, speakerRoute };
})();
