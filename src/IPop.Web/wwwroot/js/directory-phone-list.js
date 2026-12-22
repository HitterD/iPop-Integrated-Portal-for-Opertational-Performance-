// Phone people list (Components/Phone/Directory/PeoplePhone.razor): tells .NET which chunks of rows are near the screen.
const lists = new Map(); // by the component's key, so stop() works after the element has left the page
const margin = '2500px 0px'; // about two and a half screens ahead, so a fling does not outrun the drawing

export function sync(key, root, dotnet, order) {
    if (!root?.isConnected) return;
    let list = lists.get(key);
    if (!list) {
        list = { order: null, seen: new WeakSet() };
        list.io = new IntersectionObserver(entries => {
            // Hidden: every chunk would report "gone".
            if (!root.getClientRects().length) return;
            dotnet.invokeMethodAsync('OnChunks', entries.map(entry => ({ index: Number(entry.target.dataset.chunk), visible: entry.isIntersecting }))).catch(() => { });
        }, { root: root.closest('.ph-scroll'), rootMargin: margin });
        lists.set(key, list);
    }
    if (list.order !== order) {
        // Different people: observe again so every chunk reports where it is now.
        list.io.disconnect();
        list.seen = new WeakSet();
        list.order = order;
    }
    for (const chunk of root.children) {
        if (chunk.dataset.chunk === undefined || list.seen.has(chunk)) continue;
        list.io.observe(chunk);
        list.seen.add(chunk);
    }
}

export function stop(key) {
    lists.get(key)?.io.disconnect();
    lists.delete(key);
}
