// Directory desktop (Pages/Directory.Desktop.cs): endless list, the row menu next to its button, keys, the filter slider.
let dotnet = null, scroller = null, io = null, listening = false;
let placed = null, held = null, lastRow = null, hadPanel = false;
let shimmer = null, shimmerIo = null;

const pop = () => document.querySelector('.dx-pop');
const anchorOf = el => el && document.querySelector(`[data-dx-anchor="${CSS.escape(el.dataset.dxFor)}"]`);
const call = name => dotnet?.invokeMethodAsync(name).catch(() => { });

export function sync(ref, list, more) {
    dotnet = ref;
    if (!listening) listen();
    if (list && list !== scroller) {
        scroller?.removeEventListener('scroll', onScroll);
        scroller = list;
        scroller.addEventListener('scroll', onScroll, { passive: true });
        io?.disconnect();
        io = null;
    }
    watchEnd(more);
    watchShimmer();
    place();
    thumb();
    const panel = !!document.querySelector('.dx-panel');
    // Closing the profile gives the keyboard back to the row it came from.
    if (hadPanel && !panel && document.activeElement === document.body) lastRow?.focus({ preventScroll: true });
    hadPanel = panel;
}

export function top(list) { if (list) list.scrollTop = 0; }

function watchEnd(more) {
    io?.disconnect();
    const end = more && scroller?.querySelector('.dx-endless');
    if (!end) return;
    io ??= new IntersectionObserver(entries => { if (entries.some(e => e.isIntersecting)) { io.disconnect(); call('LoadNext'); } },
        { root: scroller, rootMargin: '600px 0px' });
    io.observe(end);
}

// The "Loading more" placeholders animate only while they are on screen: a shimmer below the fold never stops
// repainting and keeps an idle page busy.
function watchShimmer() {
    const end = scroller?.querySelector('.dx-endless') ?? null;
    if (end === shimmer) return;
    shimmerIo?.disconnect();
    shimmer = end;
    if (!end) return;
    shimmerIo ??= new IntersectionObserver(entries => entries.forEach(e => e.target.classList.toggle('seen', e.isIntersecting)));
    shimmerIo.observe(end);
}

function place() {
    const el = pop();
    held?.classList.remove('held');
    held = null;
    if (!el) { placed = null; return; }
    const anchor = anchorOf(el);
    if (!anchor) return;
    held = anchor;
    anchor.classList.add('held');
    const r = anchor.getBoundingClientRect(), h = el.offsetHeight, w = el.offsetWidth;
    const up = r.bottom + h + 12 > innerHeight;
    el.style.top = `${up ? Math.max(8, r.top - h - 6) : r.bottom + 6}px`;
    el.style.left = `${Math.max(8, Math.min(r.right - w, innerWidth - w - 8))}px`;
    el.classList.toggle('up', up);
    el.classList.add('placed');
    if (placed !== el.dataset.dxFor) {
        placed = el.dataset.dxFor;
        el.querySelector('button')?.focus({ preventScroll: true });
    }
}

function thumb() {
    const slider = document.querySelector('.dx-seg .dx-thumb');
    const active = slider?.parentElement.querySelector('.seg-btn.active');
    if (!active) return;
    slider.style.width = `${active.offsetWidth}px`;
    slider.style.transform = `translateX(${active.offsetLeft - slider.offsetLeft}px)`;
    slider.parentElement.classList.add('slid');
}

function onScroll() { if (pop()) call('ClosePopover'); }
function onResize() { place(); thumb(); }

function onPointer(e) {
    const row = e.target.closest?.('[data-dx-row]');
    if (row) lastRow = row;
    const el = pop();
    if (el && !el.contains(e.target) && !anchorOf(el)?.contains(e.target)) call('ClosePopover');
}

// The next or previous element of a set, so arrows walk rows and menu entries.
function step(items, from, by) { return items[(items.indexOf(from) + by + items.length) % items.length]; }

function onKey(e) {
    if (e.key === 'Escape') {
        // A modal above the page (photo, dialog, call) keeps its own Escape; so does a search box with text to clear.
        const modal = [...document.querySelectorAll('[aria-modal="true"]')].some(m => m.offsetParent !== null);
        if (e.defaultPrevented || modal || (e.target.matches?.('input[type=search]') && e.target.value)) return;
        const el = pop();
        if (el) anchorOf(el)?.focus({ preventScroll: true });
        call('OnEscape');
        return;
    }
    const arrow = e.key === 'ArrowDown' ? 1 : e.key === 'ArrowUp' ? -1 : 0;
    const menu = e.target.closest?.('.dx-pop');
    if (arrow && menu) {
        e.preventDefault();
        step([...menu.querySelectorAll('button')], e.target, arrow).focus();
        return;
    }
    if (!e.target.matches?.('[data-dx-row]')) return;
    lastRow = e.target;
    if (e.key === ' ') e.preventDefault(); // opens the person, not a page scroll
    if (!arrow) return;
    e.preventDefault();
    const rows = [...scroller.querySelectorAll('[data-dx-row]')];
    rows[Math.max(0, Math.min(rows.length - 1, rows.indexOf(e.target) + arrow))]?.focus();
}

function listen() {
    listening = true;
    document.addEventListener('keydown', onKey);
    document.addEventListener('pointerdown', onPointer, true);
    addEventListener('resize', onResize);
    document.fonts?.ready.then(thumb);
}

export function stop() {
    document.removeEventListener('keydown', onKey);
    document.removeEventListener('pointerdown', onPointer, true);
    removeEventListener('resize', onResize);
    scroller?.removeEventListener('scroll', onScroll);
    io?.disconnect();
    shimmerIo?.disconnect();
    held?.classList.remove('held');
    dotnet = scroller = io = shimmerIo = shimmer = placed = held = lastRow = null;
    listening = hadPanel = false;
}
