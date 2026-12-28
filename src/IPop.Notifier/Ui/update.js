(function () {
  const $ = s => document.querySelector(s);
  $('[data-min]').innerHTML = ICON.min; $('[data-close]').innerHTML = ICON.x;
  $('[data-min]').onclick = () => app.post({ type: 'minimize' });
  // Closing the window is the same as Later.
  $('[data-close]').onclick = () => app.post({ type: 'later' });
  $('#later').onclick = () => app.post({ type: 'later' });
  // Status next to the buttons: what is happening, or why the install could not start.
  const say = (text, kind, icon) => {
    const m = $('#msg');
    m.className = 'msg' + (text ? ' on ' + kind : '');
    m.setAttribute('role', kind === 'bad' ? 'alert' : 'status');
    m.innerHTML = text ? IC(icon) + '<span>' + app.esc(text) + '</span>' : '';
  };
  let version = '';
  $('#now').onclick = () => {
    $('#now').disabled = true; $('#later').disabled = true;
    $('#now').innerHTML = IC('loader-circle', 'spin') + ' Updating…';
    $('#now').setAttribute('aria-busy', 'true');
    say('Installing iPop Notifier ' + (version ? version + ' ' : '') + '— it closes and opens again by itself.', 'busy', 'info');
    app.post({ type: 'now' });
  };

  // "- line" / "* line" markdown bullets from the release notes; anything else is one line each.
  function lines(md) {
    return String(md || '').split(/\r?\n/).map(l => l.replace(/^\s*[-*]\s+/, '').trim()).filter(Boolean);
  }

  app.on('installBlocked', ({ message }) => {
    $('#now').disabled = false; $('#later').disabled = false;
    $('#now').textContent = 'Update now';
    $('#now').removeAttribute('aria-busy');
    say(message, 'bad', 'circle-alert');
    $('#now').focus();
  });

  app.on('update', ({ info: m }) => {
    $('#title').textContent = `iPop Notifier ${m.version} is ready`;
    $('#sub').textContent = `You have ${m.current}.`;
    version = m.version || '';
    const all = lines(m.notes), l = all.slice(0, 6);
    $('#notes').hidden = l.length === 0;
    $('#list').innerHTML = l.map(x => `<li>${app.esc(x)}</li>`).join('')
      + (all.length > 6 ? `<li class="more">and ${all.length - 6} more changes</li>` : '');
    // No auto-focus: the prompt opens over someone's typing (the window also shows without activation).
  });
  app.ready();
})();
