// Meeting rooms 10 prep screen (/calls/j/{id}): a camera preview before joining, the camera list, and Add to Calendar
// (.ics made in the page: the link in it never carries the passcode). The microphone level uses ipopAudio.startMicTest.
(function (root) {
  "use strict";
  var stream = null, el = null;

  function stop() {
    if (stream) { stream.getTracks().forEach(function (t) { try { t.stop(); } catch (e) { } }); stream = null; }
    if (el) { try { el.srcObject = null; } catch (e) { } el = null; }
  }

  async function start(video, deviceId) {
    stop();
    var md = root.navigator && root.navigator.mediaDevices;
    if (!md || !md.getUserMedia) return { ok: false, message: "This browser can't show the camera here." };
    try {
      var s = await md.getUserMedia({ video: deviceId ? { deviceId: { exact: deviceId } } : true, audio: false });
      stream = s; el = video || null;
      if (el) { el.muted = true; el.srcObject = s; try { await el.play(); } catch (e) { } }
      var t = s.getVideoTracks()[0];
      return { ok: true, id: (t && t.getSettings && t.getSettings().deviceId) || "" };
    } catch (e) {
      return { ok: false, message: e && e.name === "NotAllowedError" ? "Camera blocked. Allow it in the browser to see yourself." : "The camera couldn't start." };
    }
  }

  async function cameras() {
    var md = root.navigator && root.navigator.mediaDevices;
    if (!md || !md.enumerateDevices) return [];
    try {
      var seen = {};
      return (await md.enumerateDevices()).filter(function (d) {
        if (d.kind !== "videoinput" || !d.deviceId || seen[d.deviceId]) return false;
        seen[d.deviceId] = true; return true;
      }).map(function (d, i) { return { id: d.deviceId, label: d.label || ("Camera " + (i + 1)) }; });
    } catch (e) { return []; }
  }

  function downloadIcs(fileName, text) {
    var blob = new Blob([text], { type: "text/calendar;charset=utf-8" });
    var a = root.document.createElement("a");
    a.href = URL.createObjectURL(blob);
    a.download = fileName;
    a.rel = "noopener";
    root.document.body.appendChild(a);
    a.click();
    setTimeout(function () { URL.revokeObjectURL(a.href); a.remove(); }, 0);
  }

  root.ipopMeetingPrep = { start: start, stop: stop, cameras: cameras, downloadIcs: downloadIcs };
  root.addEventListener && root.addEventListener("pagehide", stop);
})(window);
