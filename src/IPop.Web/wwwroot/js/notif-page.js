// /notifications (Pages/Notifications.razor): what Blazor cannot do on its own — where the list is scrolled to, moving focus
// between rows, and keeping Space on a row from scrolling the list.

// The list that is on screen: the phone screen scrolls as a whole, the desktop has its own list column.
const scroller = root => root?.querySelector('.ph-screen .ph-scroll') ?? root?.querySelector('.notifs-scroll');
const reduced = () => matchMedia('(prefers-reduced-motion: reduce)').matches;

export function scrollTop(root) { return scroller(root)?.scrollTop ?? 0; }

export function toTop(root) { scroller(root)?.scrollTo({ top: 0, behavior: reduced() ? 'auto' : 'smooth' }); }

export function keys(root) {
  root?.addEventListener('keydown', e => {
    if (e.key === ' ' && e.target.classList?.contains('notifs-row')) e.preventDefault();
  });
}

export function focusRow(root, key) {
  const row = root?.querySelector(`.notifs-row[data-nkey="${CSS.escape(key)}"]`);
  if (!row) return;
  row.focus({ preventScroll: true });
  row.scrollIntoView({ block: 'nearest' });
}

// The "…" and Snooze menus open at the end of the page: the keyboard goes to their first choice.
export function focusMenu() { document.querySelector('.ctx-menu button.ctx-item:not([disabled])')?.focus({ preventScroll: true }); }
