// Phone people list (Components/Phone/Directory/PeoplePhone.razor): tells .NET which chunks of rows are near the screen.
const lists = new Map(); // by the component's key, so stop() works after the element has left the page
const margin = '2500px 0px'; // about two and a half screens ahead, so a fling does not outrun the drawing
// Safari before scroll anchoring: a chunk above the screen that turns out taller or shorter would move the reader.
const anchors = () => window.CSS?.supports?.('overflow-anchor', 'auto');

export function sync(key, root, dotnet, order) {
    if (!root?.isConnected) return;
    let list = lists.get(key);
    if (!list) {
        const scroller = root.closest('.ph-scroll');
        list = { scroller, order: null, seen: new WeakSet(), pending: new Map() };
        list.io = new IntersectionObserver(entries => {
            // Hidden behind the person screen: every chunk would report "gone" with no height.
            if (!root.getClientRects().length) return;
            const changes = entries.map(entry => {
                const index = Number(entry.target.dataset.chunk);
                const height = entry.target.getBoundingClientRect().height;
                if (entry.isIntersecting && entry.target.classList.contains('m-directory-gap')) list.pending.set(index, height);
                return { index, visible: entry.isIntersecting, height };
            });
            dotnet.invokeMethodAsync('OnChunks', changes).catch(() => { });
        }, { root: scroller, rootMargin: margin });
        lists.set(key, list);
    }
    if (list.order !== order) {
        // Different people: observe again so every chunk reports where it is now.
        list.io.disconnect();
        list.seen = new WeakSet();
        list.pending.clear();
        list.order = order;
    }
    for (const chunk of root.children) {
        if (chunk.dataset.chunk === undefined || list.seen.has(chunk)) continue;
        list.io.observe(chunk);
        list.seen.add(chunk);
    }
    keepPlace(root, list);
}

function keepPlace(root, list) {
    for (const [index, before] of list.pending) {
        const chunk = root.querySelector(`:scope > [data-chunk="${index}"]`);
        if (!chunk || chunk.classList.contains('m-directory-gap')) continue;
        list.pending.delete(index);
        if (anchors() || !list.scroller) continue;
        const box = chunk.getBoundingClientRect();
        const delta = box.height - before;
        if (delta && box.bottom - delta <= list.scroller.getBoundingClientRect().top) list.scroller.scrollTop += delta;
    }
}

// The letter index scrolls smoothly and aims once; chunks drawn on the way move the heading (Safari has no scroll
// anchoring). Once the scrolling stops, put the heading back where it belongs. A touch on the list ends this at once.
export function land(key, letter) {
    const scroller = lists.get(key)?.scroller;
    if (!scroller) return;
    let last = -1, still = 0, frames = 0, done = false;
    const end = () => {
        done = true;
        scroller.removeEventListener('touchstart', end);
        scroller.removeEventListener('wheel', end);
    };
    scroller.addEventListener('touchstart', end, { passive: true });
    scroller.addEventListener('wheel', end, { passive: true });
    const tick = () => {
        if (done || ++frames > 240 || !lists.has(key)) return end();
        still = Math.abs(scroller.scrollTop - last) < 1 ? still + 1 : 0;
        last = scroller.scrollTop;
        if (still >= 8) {
            const heading = document.getElementById('directory-letter-' + letter);
            heading?.scrollIntoView({ block: 'start', behavior: 'instant' });
            // Nothing left to move (on the spot, or the list ends first).
            if (!heading || Math.abs(scroller.scrollTop - last) < 1) return end();
            still = 0;
        }
        requestAnimationFrame(tick);
    };
    requestAnimationFrame(tick);
}

export function stop(key) {
    lists.get(key)?.io.disconnect();
    lists.delete(key);
}
