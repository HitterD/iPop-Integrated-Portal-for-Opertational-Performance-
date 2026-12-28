// Settings › Popups › Important only and Hide content: the account's settings (GET / PUT preferences/focus, contract §6),
// the same ones as on the web. Only the field changed is sent, so the other focus settings stay as they are. An older
// server (404) has neither row; Hide content shows only where the server offers it (hideContentAvailable).
// tests/notifier-settings-focus.test.cjs.
(function () {
  const { api, on: listen } = window.app;
  const PATH = 'api/notifications/v1/preferences/focus';
  const $ = id => document.getElementById(id);

  function setting(field, rowId, swId, failId, offered) {
    const row = $(rowId), sw = $(swId), fail = $(failId);
    let on = false, saving = false;
    const draw = () => { sw.classList.toggle('on', on); sw.setAttribute('aria-checked', String(on)); };
    async function toggle() {
      if (saving) return;
      saving = true; on = !on; fail.hidden = true; draw();
      const r = await api('PUT', PATH, { [field]: on });
      saving = false;
      if (r.ok && r.json) on = !!r.json[field]; else { on = !on; fail.hidden = false; }
      draw();
    }
    sw.addEventListener('click', toggle);
    sw.addEventListener('keydown', e => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); toggle(); } });
    return {
      hide: () => { row.hidden = true; },
      show(focus) {
        if (saving) return;
        row.hidden = !offered(focus);
        on = !!focus[field]; fail.hidden = true; draw();
      },
    };
  }
  const settings = [
    setting('importantOnly', 'importantRow', 'important', 'importantFail', () => true),
    setting('hideContent', 'hideContentRow', 'hideContent', 'hideContentFail', f => f.hideContentAvailable === true),
  ];

  async function load() {
    const r = await api('GET', PATH);
    if (r.status === 404) { settings.forEach(s => s.hide()); return; }
    if (r.ok && r.json) settings.forEach(s => s.show(r.json)); // not known this time: what is shown stays
  }
  listen('settings', load);
  listen('focus', load); // changed on the web or another PC
})();
