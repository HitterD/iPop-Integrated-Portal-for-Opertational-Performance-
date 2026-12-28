// Settings › Popups › Important only: the account's setting (GET / PUT preferences/focus, contract §6), the same one as
// on the web. Only the field changed is sent, so the other focus settings stay as they are. An older server (404) has no
// such row. tests/notifier-settings-focus.test.cjs.
(function () {
  const { api, on: listen } = window.app;
  const PATH = 'api/notifications/v1/preferences/focus';
  const row = document.getElementById('importantRow'), sw = document.getElementById('important'), fail = document.getElementById('importantFail');
  let on = false, saving = false;
  const draw = () => { sw.classList.toggle('on', on); sw.setAttribute('aria-checked', String(on)); };

  async function load() {
    const r = await api('GET', PATH);
    if (r.status === 404) { row.hidden = true; return; }
    if (!r.ok || !r.json || saving) return; // not known this time: what is shown stays
    on = !!r.json.importantOnly; row.hidden = false; fail.hidden = true; draw();
  }
  async function toggle() {
    if (saving) return;
    saving = true; on = !on; fail.hidden = true; draw();
    const r = await api('PUT', PATH, { importantOnly: on });
    saving = false;
    if (r.ok && r.json) on = !!r.json.importantOnly; else { on = !on; fail.hidden = false; }
    draw();
  }
  sw.addEventListener('click', toggle);
  sw.addEventListener('keydown', e => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); toggle(); } });
  listen('settings', load);
  listen('focus', load); // changed on the web or another PC
})();
