// The Inbox's official tag chips (URGENT / SIGN / KPI / INFO): the account's filter, shared with the web. Returns the
// function that draws them; D = inbox-data.js, redraw / load / failed = what inbox.js does around a change.
(function () {
  window.inboxTags = function (D, { redraw, load, failed }) {
    const bars = () => [...document.querySelectorAll('[data-tags]')];
    const draw = () => {
      const on = D.tags();
      bars().forEach(el => {
        el.hidden = !D.supported();
        el.innerHTML = window.inboxData.TAGS.map(t => `<button type="button" class="ntag ${t} ${on.includes(t) ? 'on' : ''}" data-tag="${t}" aria-pressed="${on.includes(t)}">${on.includes(t) ? IC('check') : ''}${t.toUpperCase()}</button>`).join('');
      });
      window.icons();
    };
    bars().forEach(el => el.onclick = async e => {
      const b = e.target.closest('[data-tag]'); if (!b) return;
      const tag = b.dataset.tag, on = D.tags();
      const saved = D.setTags(on.includes(tag) ? on.filter(x => x !== tag) : [...on, tag]);
      draw(); redraw();
      if (!await saved) failed();
      draw(); load();
    });
    return draw;
  };
})();
