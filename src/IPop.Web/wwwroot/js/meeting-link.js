// Meeting links (Meeting rooms 10): /calls/j/{9-digit Meeting ID}#p={6-digit passcode}.
// Runs in <head>, before Blazor and before anything reads the address: the passcode is moved from the fragment into
// sessionStorage (this tab only) and the fragment is removed from the address bar and the history entry. A fragment is
// never sent to a server, a proxy log or a Referer; after this it is not in the address bar either.
(function (root) {
  "use strict";
  var PREFIX = "ipop.meet.pc.";
  var store = function () { try { return root.sessionStorage; } catch (e) { return null; } };

  function codeOf(path) {
    var m = /^\/calls\/j\/([1-9][0-9]{8})\/?$/i.exec(path || "");
    return m ? m[1] : null;
  }

  function capture(loc, hist) {
    var code = codeOf(loc.pathname);
    if (!code || !loc.hash) return null;
    var m = /(?:^#|&)p=([0-9]{6})(?:&|$)/.exec(loc.hash);
    var s = store();
    if (m && s) { try { s.setItem(PREFIX + code, m[1]); } catch (e) { } }
    // Strip the fragment whatever it held (a broken one too), keeping any query.
    try { hist.replaceState(hist.state, "", loc.pathname + loc.search); } catch (e) { }
    return code;
  }

  var api = {
    codeOf: codeOf,
    capture: capture,
    /// The page calls this too: a link opened inside iPop (Blazor navigates without a page load) never ran the head
    /// script. Returns the Meeting ID when the address had a fragment to clean, else null.
    captureNow: function () { return root.location && root.history ? capture(root.location, root.history) : null; },
    /// The passcode remembered for this Meeting ID in this tab, or null.
    take: function (code) { var s = store(); try { return s ? s.getItem(PREFIX + code) : null; } catch (e) { return null; } },
    /// Remember a typed passcode (Join a meeting) for the page it opens.
    keep: function (code, passcode) {
      var s = store();
      if (s && codeOf("/calls/j/" + code) && /^[0-9]{6}$/.test(passcode || "")) { try { s.setItem(PREFIX + code, passcode); } catch (e) { } }
    },
    forget: function (code) { var s = store(); try { if (s) s.removeItem(PREFIX + code); } catch (e) { } },
    /// Sign-out: no meeting passcode outlives the session.
    clearAll: function () {
      var s = store();
      if (!s) return;
      try {
        for (var i = s.length - 1; i >= 0; i--) { var k = s.key(i); if (k && k.indexOf(PREFIX) === 0) s.removeItem(k); }
      } catch (e) { }
    }
  };
  root.ipopMeetingLink = api;
  if (root.location && root.history) capture(root.location, root.history);
  if (typeof module !== "undefined" && module.exports) module.exports = api;
})(typeof window !== "undefined" ? window : globalThis);
