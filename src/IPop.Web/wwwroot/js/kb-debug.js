// TEMPORARY (BIGIS 1059): keyboard numbers from a real iPhone. Remove this file, its <script> in index.html,
// its line in tests/asset-versions.json and tests/kb-debug.test.cjs once the bug is solved.
// Off unless the address, or a tapped link (the installed app has no address bar), has ?kbdebug=1; ?kbdebug=0 turns
// it off. The flag lives in sessionStorage. Only reads the page; nothing leaves the phone except through Copy.
(function (root) {
  const KEY = 'ipop-kbdebug', doc = root.document;
  let stop = null, pending = false;

  function flag(url) {
    const m = /[?&]kbdebug=([01])(?=&|#|$)/.exec(String(url || ''));
    return m ? m[1] === '1' : null;
  }
  function apply(on) {
    if (!on) pending = false;
    try { on ? root.sessionStorage.setItem(KEY, '1') : root.sessionStorage.removeItem(KEY); } catch { }
    if (on && !doc.body) {
      if (!pending) {
        pending = true;
        doc.addEventListener('DOMContentLoaded', () => {
          const run = pending; pending = false;
          if (run) apply(true);
        }, { once: true });
      }
      return;
    }
    if (on && !stop) stop = start();
    else if (!on && stop) { stop(); stop = null; }
  }

  function start() {
    const vv = root.visualViewport, n = v => Math.round(v * 10) / 10;
    const box = doc.createElement('div'), probe = doc.createElement('div');
    box.id = 'kb-debug';
    box.style.cssText = 'position:fixed;right:4px;z-index:2147483647;max-width:250px;padding:5px 7px;border-radius:8px;background:rgba(0,0,0,.72);color:#fff;font:9px/1.3 ui-monospace,Menlo,monospace;pointer-events:none;white-space:pre-wrap;overflow-wrap:anywhere';
    probe.style.cssText = 'position:fixed;top:0;left:0;width:0;height:100dvh;padding-bottom:env(safe-area-inset-bottom,0px);box-sizing:content-box;visibility:hidden;pointer-events:none';
    const bar = doc.createElement('div'), text = doc.createElement('div');
    const button = (label, act) => {
      const b = doc.createElement('button');
      b.type = 'button'; b.textContent = label;
      b.style.cssText = 'pointer-events:auto;margin:0 4px 4px 0;padding:6px 9px;border:0;border-radius:6px;background:#fff;color:#000;font:600 11px sans-serif';
      b.addEventListener('pointerdown', e => e.preventDefault()); // keep the keyboard open
      b.addEventListener('mousedown', e => e.preventDefault());
      b.addEventListener('click', act);
      bar.append(b);
      return b;
    };
    const copy = button('Copy', async () => {
      const json = JSON.stringify({ now: read(), smallest, log }, null, 1);
      try { await root.navigator.clipboard.writeText(json); copy.textContent = 'Copied'; }
      catch { copy.textContent = 'Copy failed'; }
      setTimeout(() => { copy.textContent = 'Copy'; }, 1500);
    });
    const mini = button('Hide', () => { text.hidden = !text.hidden; mini.textContent = text.hidden ? 'Show' : 'Hide'; });
    button('Close', () => apply(false));
    box.append(bar, text);
    doc.body.append(probe, box);

    const rect = sel => {
      const e = [...doc.querySelectorAll(sel)].find(x => x.getClientRects().length);
      if (!e) return null;
      const b = e.getBoundingClientRect();
      return { top: n(b.top), bottom: n(b.bottom), h: n(b.height) };
    };
    const css = (sel, name) => { const e = doc.querySelector(sel); return e ? root.getComputedStyle(e).getPropertyValue(name).trim() : null; };
    const pin = file => {
      const e = doc.querySelector(`link[href*="${file}"],script[src*="${file}"]`);
      return e ? (/[?&]v=([^&]+)/.exec(e.href || e.src) || [])[1] || 'no v' : 'missing';
    };
    const ua = root.navigator.userAgent;
    const read = () => ({
      innerHeight: root.innerHeight, clientHeight: doc.documentElement.clientHeight,
      dvh100: n(parseFloat(root.getComputedStyle(probe).height)), screenHeight: root.screen.height,
      vvHeight: vv && n(vv.height), vvTop: vv && n(vv.offsetTop), vvScale: vv && vv.scale, scrollY: n(root.scrollY),
      fixedTop: n(probe.getBoundingClientRect().top), pageTop: n(doc.documentElement.getBoundingClientRect().top),
      safeB: root.getComputedStyle(probe).paddingBottom, mSafeB: css('.main-panel', '--m-safe-b'),
      phKb: css('html', '--ph-kb'), phVh: css('html', '--ph-vh'), phVt: css('html', '--ph-vt'), body: doc.body.className,
      shell: rect('.shell'), header: rect('.conv-header'), composer: rect('.composer.v6-composer'),
      v: { kit: pin('js/ph-kit.js'), shell: pin('mobile/shell.css'), chat: pin('mobile/chat.css') },
      mode: root.navigator.standalone === true || root.matchMedia('(display-mode: standalone)').matches ? 'standalone' : 'browser',
      os: (/OS (\d+[_\d]*) like/.exec(ua) || [])[1] || ua.slice(0, 60), safari: (/Version\/([\d.]+)/.exec(ua) || [])[1] || null,
    });

    const log = [];      // last 5 events; the same trigger in a row is one line with a count
    let smallest = null; // the reading with the least visible height: survives closing the keyboard before Copy
    let raf = 0, settle = 0;
    const r = o => (o ? `${o.top}..${o.bottom} h${o.h}` : '-');
    function draw(s) {
      // iOS pans fixed boxes away with the page: follow the visible part.
      box.style.top = (vv ? vv.offsetTop : 0) + 64 + 'px';
      text.textContent = [
        `inner ${s.innerHeight} client ${s.clientHeight} dvh ${s.dvh100} screen ${s.screenHeight}`,
        `vv h${s.vvHeight} top${s.vvTop} x${s.vvScale} scrollY ${s.scrollY}`,
        `fixedTop ${s.fixedTop} pageTop ${s.pageTop}`,
        `safe-b ${s.safeB} --m-safe-b ${s.mSafeB}`,
        `--ph-kb ${s.phKb} vh ${s.phVh || '-'} vt ${s.phVt || '-'}`,
        `body ${s.body || '-'}`,
        `shell ${r(s.shell)}`, `header ${r(s.header)}`, `composer ${r(s.composer)}`,
        `v kit ${s.v.kit} shell ${s.v.shell} chat ${s.v.chat}`,
        `${s.mode} iOS ${s.os} Safari ${s.safari || '-'}`,
        ...log.map(e => `${e.at} ${e.on} x${e.count} i${e.s.innerHeight} v${e.s.vvHeight}+${e.s.vvTop}`),
      ].join('\n');
    }
    function note(on) {
      const s = read(), last = log[log.length - 1], at = new Date().toTimeString().slice(0, 8);
      if (last && last.on === on) Object.assign(last, { at, s, count: last.count + 1 });
      else { log.push({ at, on, count: 1, s }); if (log.length > 5) log.shift(); }
      if (!smallest || s.vvHeight <= smallest.vvHeight) smallest = s;
      draw(s);
    }
    const seen = name => () => {
      root.cancelAnimationFrame(raf); raf = root.requestAnimationFrame(() => note(name)); // after ph-kit.js reacted
      clearTimeout(settle); settle = setTimeout(() => note('settled'), 500);
    };
    const on = [[root, 'resize', 'win resize'], [root, 'scroll', 'win scroll'], [doc, 'focusin', 'focusin'], [doc, 'focusout', 'focusout']];
    if (vv) on.push([vv, 'resize', 'vv resize'], [vv, 'scroll', 'vv scroll']);
    const bound = on.map(([t, type, name]) => { const f = seen(name); t.addEventListener(type, f, { passive: true }); return () => t.removeEventListener(type, f); });
    note('start');
    return () => { bound.forEach(off => off()); root.cancelAnimationFrame(raf); clearTimeout(settle); box.remove(); probe.remove(); };
  }

  // A link tapped in a chat navigates inside the app without loading the page again.
  root.addEventListener('click', e => {
    const a = e.target && e.target.closest && e.target.closest('a[href*="kbdebug="]');
    const on = a ? flag(a.getAttribute('href')) : null;
    if (on !== null) apply(on);
  }, true);

  const asked = flag(root.location.search);
  let stored = false;
  try { stored = root.sessionStorage.getItem(KEY) === '1'; } catch { }
  if (asked !== null) apply(asked);
  else if (stored) apply(true);
})(window);
