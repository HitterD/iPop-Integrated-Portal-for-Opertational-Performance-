// Invite panel (Meeting rooms 10). whatsApp(text, uri): the whole invitation goes to the clipboard first, then the WhatsApp
// app is opened with it (whatsapp://send?text=…). No web address is ever used: https://wa.me/?text=… would put the passcode
// in a request to a web server. A browser never says whether an app opened, so the panel tells the user the text is copied.
(function (root) {
  "use strict";
  /// Hands an app address to the system through a new tab (the browser closes it once the app opens). Never in this page: that
  /// navigation fires beforeunload and LiveKit leaves the meeting on it; and never in a frame: the site's CSP refuses it.
  function openApp(uri) {
    var a = root.document.createElement("a");
    a.href = uri;
    a.target = "_blank";
    a.rel = "noopener noreferrer";
    a.style.display = "none";
    root.document.body.appendChild(a);
    a.click();
    a.remove();
  }

  var api = {
    whatsApp: async function (text, uri) {
      var ok = false;
      try { ok = await root.ipopLinks.copy(text); } catch (e) { }
      if (/^whatsapp:\/\/send\?text=/.test(uri)) {
        openApp(uri);
      }
      return !!ok;
    },
    /// The booking detail's Invite button: brings the panel into view and focuses its main button.
    reveal: function (el) {
      var panel = el && el.closest ? (el.closest(".mk-detail") || root.document).querySelector(".minv") : null;
      if (!panel) return false;
      var still = root.matchMedia && root.matchMedia("(prefers-reduced-motion: reduce)").matches;
      panel.scrollIntoView({ block: "center", behavior: still ? "auto" : "smooth" });
      var b = panel.querySelector(".minv-copy");
      if (b) b.focus({ preventScroll: true });
      return true;
    }
  };
  root.ipopInvite = api;
  if (typeof module !== "undefined" && module.exports) module.exports = api;
})(typeof window !== "undefined" ? window : globalThis);
