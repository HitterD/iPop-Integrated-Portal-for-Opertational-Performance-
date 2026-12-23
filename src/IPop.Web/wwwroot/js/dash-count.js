// Dashboard numbers and live rows (desktop and phone).
// Blazor renders each number empty with data-count; this fills it in after every render: it counts up on the
// first paint and rolls to the new value when a live update changes it. Reduced motion: it is just set.
(() => {
  const root = () => document.querySelector('.dw-in.dashx, .m-dx');
  const still = () => matchMedia('(prefers-reduced-motion: reduce)').matches;
  const MS = 240;
  let lost = null, onVisible = null;

  const roll = (el, from, to) => {
    const run = el._run = {};
    const t0 = performance.now();
    const step = (t) => {
      if (el._run !== run) return;
      const p = Math.min(1, Math.max(0, t - t0) / MS);
      el.textContent = Math.round(from + (to - from) * (1 - Math.pow(1 - p, 3)));
      if (p < 1) requestAnimationFrame(step);
    };
    el.textContent = from;
    requestAnimationFrame(step);
  };

  window.ipopDashCount = function () {
    const host = root();
    if (!host) return;
    host.querySelectorAll('[data-count]').forEach((el) => {
      const to = +el.dataset.count || 0, from = +(el.dataset.done ?? 0);
      if (el.dataset.done === String(to)) return;
      el.dataset.done = String(to);
      if (still() || document.hidden || from === to) { el._run = null; el.textContent = to; return; }
      roll(el, from, to);
    });
    // The row that held keyboard focus is gone: keep the focus in its card instead of dropping it to the page.
    if (lost && document.activeElement === document.body) {
      host.querySelector(`[data-w="${lost}"] :is(button, a)`)?.focus({ preventScroll: true });
    }
    lost = null;
  };

  window.ipopDash = {
    hidden: () => document.hidden,

    // Someone is pointing at the card or moving through it with the keyboard: its rows must not shift now.
    busy(card) {
      const el = root()?.querySelector(`[data-w="${card}"]`);
      return !!el && ((matchMedia('(hover: hover)').matches && el.matches(':hover')) || !!el.querySelector(':focus-visible'));
    },

    // Folds the rows with these data-k keys away; resolves when they can be removed.
    async leave(keys) {
      const host = root();
      const rows = host ? [...host.querySelectorAll('[data-k]')].filter((r) => keys.includes(r.dataset.k)) : [];
      const held = rows.find((r) => r.contains(document.activeElement));
      if (held) {
        const card = held.closest('[data-w]');
        lost = card?.dataset.w ?? null;
        const all = card ? [...card.querySelectorAll('[data-k]')] : [], at = all.indexOf(held);
        const next = all.slice(at + 1).concat(all.slice(0, at).reverse()).find((r) => !rows.includes(r));
        next?.querySelector('button, a')?.focus({ preventScroll: true });
      }
      if (still()) return;
      rows.forEach((r) => { r.style.height = r.offsetHeight + 'px'; void r.offsetHeight; r.classList.add('dashx-out'); });
      if (rows.length) await new Promise((ok) => setTimeout(ok, 200));
    },

    watch(page) {
      this.unwatch();
      onVisible = () => { if (!document.hidden) page.invokeMethodAsync('OnTabVisible').catch(() => {}); };
      document.addEventListener('visibilitychange', onVisible);
    },
    unwatch() {
      if (onVisible) document.removeEventListener('visibilitychange', onVisible);
      onVisible = null;
    },
  };
})();
