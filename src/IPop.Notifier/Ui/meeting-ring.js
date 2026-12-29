// The meeting ring card: who invites me to which meeting, Decline or Join (NotifierApp.Ring.cs does the rest).
(function () {
  const { post, esc } = window.app;
  app.on('ring', m => {
    const details = [m.title, m.room, m.people > 1 ? `${m.people} people` : ''].filter(Boolean).join(' · ');
    const root = document.getElementById('root');
    root.innerHTML = `<div class="ring" role="alertdialog" aria-label="Meeting invitation from ${esc(m.from)}" data-drag>
      <div class="main">
        <span class="who" style="background:${avatarColor(m.from)}" aria-hidden="true">${esc(initials(m.from))}</span>
        <div class="txt"><b>${esc(m.from)}</b><span class="state">${IC('video')}Meeting invitation…</span><span title="${esc(details)}">${esc(details)}</span></div>
        <button class="x" data-a="close" title="Close" aria-label="Close">${ICON.x}</button>
      </div>
      <div class="acts">
        <button class="decline" data-a="decline">${IC('phone-off')}Decline</button>
        <button class="join" data-a="join">${IC('video')}Join</button>
      </div></div>`;
    root.querySelectorAll('[data-a]').forEach(b => b.onclick = () => {
      // One answer only, however fast the clicks.
      root.querySelectorAll('[data-a]').forEach(x => x.disabled = true);
      post({ type: b.dataset.a });
    });
  });
  app.ready();
})();
