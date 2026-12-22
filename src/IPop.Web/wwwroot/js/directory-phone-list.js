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

export function stop(key) {
    lists.get(key)?.io.disconnect();
    lists.delete(key);
}
