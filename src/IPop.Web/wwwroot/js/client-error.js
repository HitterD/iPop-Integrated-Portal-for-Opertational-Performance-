// "An unhandled error has occurred" (#blazor-error-ui) used to be a dead end with no trace on the server.
// When Blazor shows that bar this script:
//  1. reports it once per page to POST /api/diagnostics/client-error (no token, no query string; the server scrubs
//     and rate limits too), so a broken page or deploy shows up in the API log;
//  2. asks version-check.js whether a new version was deployed. The usual cause is a tab still running the
//     previous build against the new API and scripts. If so, it reloads once (at most one automatic reload per
//     5 minutes per tab, so a build that fails on load cannot loop), unless a call or a draft is open.
(function () {
  const RELOAD_KEY = 'ipop.errReloadAt', RELOAD_GAP_MS = 5 * 60 * 1000;
  let last = '', reported = false, handled = false;

  const text = v => (v && (v.stack || v.message)) || String(v);
  const origError = console.error.bind(console);
  console.error = function (...args) {
    try { last = args.map(text).join(' ').slice(0, 4000); } catch { }
    origError(...args);
  };
  addEventListener('error', e => { last = text(e.error || e.message).slice(0, 4000); });
  addEventListener('unhandledrejection', e => { last = text(e.reason).slice(0, 4000); });

  function report(kind) {
    if (reported) return;
    reported = true;
    const nl = last.indexOf('\n');
    const body = JSON.stringify({
      kind, path: location.pathname,
      message: (nl > 0 ? last.slice(0, nl) : last).slice(0, 500),
      stack: (nl > 0 ? last.slice(nl + 1) : '').slice(0, 2000),
      version: (window.ipopVersion && window.ipopVersion.current && window.ipopVersion.current()) || '',
    });
    try { fetch('/api/diagnostics/client-error', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body, keepalive: true, credentials: 'omit' }).catch(() => { }); } catch { }
  }

  function mayAutoReload() {
    try {
      const at = +sessionStorage.getItem(RELOAD_KEY) || 0;
      if (Date.now() - at < RELOAD_GAP_MS) return false;
      sessionStorage.setItem(RELOAD_KEY, String(Date.now()));
      return true;
    } catch { return false; }
  }

  async function onShown(ui) {
    if (handled) return;
    handled = true;
    report('unhandled');
    let newer = false;
    try { newer = !!(window.ipopVersion && window.ipopVersion.newer && await window.ipopVersion.newer()); } catch { }
    const msg = ui.querySelector('.msg');
    if (newer && !(window.ipopVersion.busy && window.ipopVersion.busy()) && mayAutoReload()) {
      if (msg) msg.textContent = 'iPop was updated. Reloading…';
      location.reload();
      return;
    }
    if (msg && newer) msg.textContent = 'A new version of iPop is available. Reload to continue.';
  }

  function watch() {
    const ui = document.getElementById('blazor-error-ui');
    if (!ui) return;
    const check = () => { if (getComputedStyle(ui).display !== 'none') onShown(ui); };
    new MutationObserver(check).observe(ui, { attributes: true, attributeFilter: ['style', 'class'] });
    check();
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', watch); else watch();

  // A microphone that failed or sound that was blocked in a call (call-devices.js, meeting-rooms.js, webrtc-audio.js…): the step
  // and the browser's error name only, once per page each. Never a device name, a person or a meeting.
  const audioSent = new Set();
  function audio(step, name) {
    const message = `${step} ${name || 'Error'}`.replace(/[^\w .-]/g, '').slice(0, 80);
    if (audioSent.has(message) || audioSent.size >= 10) return;
    audioSent.add(message);
    const body = JSON.stringify({ kind: 'audio', path: '/' + (location.pathname.split('/')[1] || ''), message, stack: '',
      version: (window.ipopVersion && window.ipopVersion.current && window.ipopVersion.current()) || '' });
    try { fetch('/api/diagnostics/client-error', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body, keepalive: true, credentials: 'omit' }).catch(() => { }); } catch { }
  }

  window.ipopClientError = { report, audio, last: () => last };
})();
