// Seasonal Christmas theme scheduler (1-31 December WIB, UTC+7) and tree/snow lifecycle.
// Pure scheduling helpers are exported for Node tests; in browsers exposes window.ipopSeasonal.
(function (root) {
  'use strict';

  const WIB_OFFSET_MS = 7 * 3600 * 1000;
  const MAX_TIMER_MS = 3600 * 1000;
  const RAYS = 'M0 -11 2 -2 8 0 2 2 0 11 -2 2 -8 0 -2 -2Z M-5 -5 0 -2 5 -5 2 0 5 5 0 2 -5 5 -2 0Z';
  const OUTLINE = 'M80 23 Q75 39 59 53 Q67 53 70 52 Q63 65 46 77 Q52 78 60 77 Q53 90 34 101 Q42 103 51 102 Q41 116 20 128 Q47 135 80 133 Q113 135 140 128 Q119 116 109 102 Q118 103 126 101 Q107 90 100 77 Q108 78 114 77 Q97 65 90 52 Q93 53 101 53 Q85 39 80 23Z';
  const TIERS = [
    ['M24 127 Q76 131 113 107', [[28,127],[41,127],[53,126],[66,124],[78,122],[90,118],[102,113],[112,107]]],
    ['M122 100 Q79 102 55 84', [[120,100],[109,100],[97,99],[85,97],[74,94],[64,90],[56,85]]],
    ['M50 76 Q79 78 98 62', [[52,76],[63,76],[74,74],[85,70],[96,63]]],
    ['M99 52 Q75 51 67 42', [[96,52],[85,50],[76,48],[68,43]]]
  ];
  const STARS = [[21,79,.35],[50,30,.29],[120,49,.45],[143,93,.29],[32,53,.16],[103,22,.18],[9,109,.18],[130,66,.17]];
  const SPECKS = [[23,63],[39,87],[52,48],[36,40],[61,19],[67,30],[107,39],[128,32],[139,74],[117,91],[131,110],[14,94],[89,65],[65,111],[90,109],[83,87],[75,61]];

  function isDecemberWib(nowMs = Date.now()) {
    return new Date(nowMs + WIB_OFFSET_MS).getUTCMonth() === 11;
  }

  function msUntilNextWibMonthChange(nowMs = Date.now()) {
    const wib = new Date(nowMs + WIB_OFFSET_MS);
    const nextMonthStartUtc = Date.UTC(wib.getUTCFullYear(), wib.getUTCMonth() + 1, 1) - WIB_OFFSET_MS;
    return Math.max(100, nextMonthStartUtc - nowMs);
  }

  function shouldActivateXmas({ nowMs = Date.now(), optedOut = false } = {}) {
    return !optedOut && isDecemberWib(nowMs);
  }

  function sweepMarkup(tier, index) {
    const [curve, dots] = tier;
    const lights = dots.map(([x, y], n) => {
      const r = n % 3 === 0 ? 2.1 : 1.45;
      return `<circle fill="url(#xm-fir-warm)" cx="${x}" cy="${y}" r="${r * 4.3}"/>` +
        `<circle fill="#fff0c4" cx="${x}" cy="${y}" r="${r}"/>`;
    }).join('');
    return `<path d="${curve}" stroke="#e3bb76" stroke-width="1.15" fill="none"/>` +
      `<g class="glow" style="--phase:${(-8.6 + index * 1.35).toFixed(2)}s">` +
      `<path d="${curve}" stroke="#fff3cc" stroke-width="1.8" fill="none"/>${lights}</g>`;
  }

  function largeTreeMarkup() {
    return `<svg class="full-fir" viewBox="0 0 160 152" xmlns="http://www.w3.org/2000/svg">` +
      `<defs>` +
      `<linearGradient id="xm-fir-leaf" x2=".22" y2="1"><stop stop-color="#3b7654" stop-opacity=".55"/><stop offset="1" stop-color="#164334" stop-opacity=".16"/></linearGradient>` +
      `<linearGradient id="xm-fir-wire" x2="1" y2=".24"><stop stop-color="#ae8143"/><stop offset=".38" stop-color="#ffe7af"/><stop offset=".64" stop-color="#c99756"/><stop offset="1" stop-color="#f8d896"/></linearGradient>` +
      `<radialGradient id="xm-fir-warm"><stop stop-color="#fff4cd" stop-opacity=".88"/><stop offset=".35" stop-color="#ffc363" stop-opacity=".38"/><stop offset="1" stop-color="#ffd083" stop-opacity="0"/></radialGradient>` +
      `</defs>` +
      `<g fill="#e5bb74">${STARS.map(([x, y, k]) => `<path d="${RAYS}" transform="translate(${x} ${y}) scale(${k})"/>`).join('')}` +
      `${SPECKS.map(([x, y], n) => `<circle cx="${x}" cy="${y}" r="${n % 2 ? 1.1 : .8}"/>`).join('')}</g>` +
      `<g fill="none" stroke="url(#xm-fir-wire)" stroke-linecap="round" stroke-linejoin="round">` +
      `<path d="M0 139 Q32 130 72 141 T160 137 M13 145 Q34 137 65 143 Q99 151 149 142" opacity=".52"/>` +
      `<path d="M76 133 L75 141 H85 L84 133"/>` +
      `<path d="${OUTLINE}" stroke-width="1.65" fill="url(#xm-fir-leaf)"/>` +
      `<path opacity=".65" d="M34 101 Q74 113 105 103 M100 78 Q72 83 46 77 M70 52 Q82 55 99 53 M20 128 Q75 143 140 128"/>` +
      `<path opacity=".7" d="M66 52 77 41 M51 77 63 68 M113 98 106 91 M129 126 118 120 M44 120 50 115 M94 47 87 39"/>` +
      `</g>${TIERS.map(sweepMarkup).join('')}` +
      `<circle cx="80" cy="15" r="15" fill="url(#xm-fir-warm)" class="glow" style="--phase:-3.1s"/>` +
      `<path d="${RAYS}" transform="translate(80 15) scale(1.15)" fill="#ffecb8"/></svg>`;
  }

  function miniTreeMarkup() {
    return `<svg class="mini-fir" viewBox="0 0 40 48" xmlns="http://www.w3.org/2000/svg">` +
      `<path d="M20 9 Q17 16 12 20 L16 20 Q13 26 8 29 L13 29 Q9 35 4 38 Q19 43 36 38 Q31 35 27 29 L32 29 Q27 26 24 20 L28 20 Q23 16 20 9Z M18 41 V44 H22 V41" fill="none" stroke="currentColor" stroke-linecap="round" stroke-width="1.6" stroke-linejoin="round"/>` +
      `<g fill="currentColor" stroke="currentColor" stroke-width="1.15">` +
      `<path class="glow" style="--phase:-8.6s" d="M7 38 Q21 37 28 31" fill="none"/>` +
      `<path class="glow" style="--phase:-6.6s" d="M30 29 Q20 29 14 23" fill="none"/>` +
      `<path class="glow" style="--phase:-4.6s" d="M13 20 Q21 19 24 16" fill="none"/>` +
      `<path d="${RAYS}" transform="translate(20 5) scale(.45)"/>` +
      `<circle cx="8" cy="16" r=".45"/><circle cx="33" cy="23" r=".7"/><circle cx="29" cy="10" r=".5"/></g></svg>`;
  }

  function createController(deps) {
    const doc = deps.document;
    const win = deps.window;
    let getNow = deps.now || (() => Date.now());
    const setTimer = deps.setTimeoutFn || setTimeout;
    const clearTimer = deps.clearTimeoutFn || clearTimeout;

    let optedOut = false;
    let timerId = 0;
    let started = false;
    let io = null;
    let observed = new WeakSet();

    function syncTrees(active) {
      const hosts = doc.querySelectorAll ? doc.querySelectorAll('[data-xmas-tree]') : [];
      for (const host of hosts) {
        if (!active) {
          if (host.innerHTML) host.innerHTML = '';
          host.classList?.remove('out-of-view');
          continue;
        }
        const kind = host.getAttribute('data-xmas-tree');
        if (!host.firstElementChild) {
          host.innerHTML = kind === 'sidebar' ? largeTreeMarkup() + miniTreeMarkup() : miniTreeMarkup();
        }
        if (typeof win.IntersectionObserver === 'function' && !observed.has(host)) {
          if (!io) {
            io = new win.IntersectionObserver(entries => {
              for (const e of entries) e.target.classList.toggle('out-of-view', !e.isIntersecting);
            });
          }
          observed.add(host);
          io.observe(host);
        }
      }
      if (!active) {
        if (io) {
          io.disconnect();
          io = null;
        }
        observed = new WeakSet();
      }
    }

    function syncVisibility() {
      doc.documentElement.classList.toggle('xm-paused', Boolean(doc.hidden));
    }

    function scheduleNext(nowMs) {
      if (timerId) { clearTimer(timerId); timerId = 0; }
      const delay = Math.min(MAX_TIMER_MS, msUntilNextWibMonthChange(nowMs) + 20);
      timerId = setTimer(() => sync(), delay);
    }

    function sync(explicitNowMs) {
      const nowMs = typeof explicitNowMs === 'number' ? explicitNowMs : getNow();
      const active = shouldActivateXmas({ nowMs, optedOut });
      const html = doc.documentElement;
      html.classList.toggle('theme-xmas', active);
      syncVisibility();
      syncTrees(active);
      if (win.ipopChristmasSnow && typeof win.ipopChristmasSnow.sync === 'function') {
        win.ipopChristmasSnow.sync();
      }
      scheduleNext(nowMs);
      return active;
    }

    function setOptOut(value) {
      optedOut = Boolean(value);
      return sync();
    }

    function setClock(fn) {
      getNow = typeof fn === 'function' ? fn : () => Date.now();
      return sync();
    }

    function start() {
      if (!started) {
        started = true;
        doc.addEventListener('visibilitychange', () => { syncVisibility(); sync(); });
        win.addEventListener('focus', () => sync());
      }
      return sync();
    }

    return {
      start,
      sync,
      refresh: () => sync(),
      setOptOut,
      isOptedOut: () => optedOut,
      isActive: () => doc.documentElement.classList.contains('theme-xmas'),
      setClock,
    };
  }

  if (typeof module === 'object' && module.exports) {
    module.exports = { isDecemberWib, msUntilNextWibMonthChange, shouldActivateXmas, createController };
  }

  if (root && root.document) {
    const ctrl = createController({ document: root.document, window: root });
    root.ipopSeasonal = ctrl;
    ctrl.start();
  }
})(typeof window !== 'undefined' ? window : null);
