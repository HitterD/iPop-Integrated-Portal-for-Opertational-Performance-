// People lists (Ctrl+K, phone search, chat sidebar): ask for the next page when the end of the list
// is about to scroll into view. Works with whatever ancestor scrolls (the palette box, the sidebar,
// the phone sheet): the sentinel is a tall invisible strip at the end of the list, so the page
// loads before the reader reaches the last row, and no scroll listener runs while scrolling.
// The sentinel is a new element after every page, so the observer is kept per list (root), not per sentinel:
// observing again drops the previous one instead of leaving one behind per page.
const watchers = new WeakMap();

export function observe(root, sentinel, dotnet) {
  stop(root);
  if (!root || !sentinel || typeof IntersectionObserver === 'undefined') return;
  const io = new IntersectionObserver(entries => {
    if (entries.some(e => e.isIntersecting)) dotnet.invokeMethodAsync('NearEnd').catch(() => { });
  });
  io.observe(sentinel);
  watchers.set(root, io);
}

export function stop(root) {
  const io = root && watchers.get(root);
  if (io) { io.disconnect(); watchers.delete(root); }
}

// Keyboard selection moved: keep the active row inside the list's scroll box (below the sticky header).
// The rows carry scroll-margin-top (people-results.css) so "nearest" never parks one under the header.
export function reveal(root, selector) {
  const row = root && root.querySelector(selector || '.ppl-on');
  if (row && row.scrollIntoView) row.scrollIntoView({ block: 'nearest' });
}

