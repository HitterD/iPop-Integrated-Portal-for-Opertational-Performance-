// Directory phone screen (Pages/Directory.Phone.cs): the A–Z rail, hiding the keyboard on scroll, the bars.
const letters = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ'.split('');
let root = null, scroller = null, rail = null, bubble = null, dragging = false, frame = 0, choosing = false, hidTabbar = false;
let starts = [], listTop = 0, current = null; // read once per render, so scrolling reads no layout

// The list's data-letters ("A:0;B:1054;"): where each letter starts inside the list, in pixels.
export function offsets(text) {
    return new Map((text || '').split(';').filter(Boolean).map(x => { const [l, top] = x.split(':'); return [l, Number(top)]; }));
}

// Where to scroll for a letter: its own start, else the letter before it, else the first one.
export function target(map, letter) {
    if (map.has(letter)) return map.get(letter);
    const before = [...map.keys()].filter(l => l <= letter).sort().pop() ?? [...map.keys()].sort()[0];
    return before === undefined ? null : map.get(before);
}

// Straight there, at once: row heights are fixed, so there is nothing to correct afterwards and a new letter simply
// replaces the old one. Hiding the overflow for a moment also stops a fling that is still running (iOS).
export function jump(box, list, letter) {
    const top = target(offsets(list.dataset.letters), letter);
    if (top === null) return;
    box.style.overflowY = 'hidden';
    box.scrollTop = list.getBoundingClientRect().top - box.getBoundingClientRect().top + box.scrollTop + top;
    box.style.overflowY = '';
}

const list = () => scroller?.querySelector('.m-directory-people');

function draw() {
    if (!rail) return;
    const map = offsets(list()?.dataset.letters);
    rail.hidden = map.size < 5;
    root.toggleAttribute('data-rail', !rail.hidden); // an attribute Blazor does not write, so it survives renders
    if (!rail.children.length) rail.append(...letters.map(l => Object.assign(document.createElement('span'), { textContent: l })));
    for (const span of rail.children) span.classList.toggle('no', !map.has(span.textContent));
    starts = [...map];
    const l = list();
    listTop = l ? l.getBoundingClientRect().top - scroller.getBoundingClientRect().top + scroller.scrollTop : 0;
    current = undefined;
    mark();
}

// The letter the reader is in.
function mark() {
    if (!rail || rail.hidden) return;
    const into = scroller.scrollTop - listTop + 8;
    let now = null;
    if (into > -40) for (const [letter, top] of starts) { if (top <= into) now = letter; else break; }
    if (now === current) return;
    current = now;
    for (const span of rail.children) span.classList.toggle('on', span.textContent === now);
}

function at(event) {
    const spans = rail.children;
    const first = spans[0].getBoundingClientRect(), last = spans[spans.length - 1].getBoundingClientRect();
    const i = Math.max(0, Math.min(25, Math.floor((event.clientY - first.top) / ((last.bottom - first.top) / 26))));
    step(i);
    bubble.style.transform = `translateY(${event.clientY - rail.parentElement.getBoundingClientRect().top - 28}px)`;
}

function step(i) {
    const letter = letters[i];
    rail.setAttribute('aria-valuenow', String(i + 1));
    rail.setAttribute('aria-valuetext', letter);
    bubble.textContent = letter;
    const l = list();
    if (l) jump(scroller, l, letter);
    mark();
}

function down(e) {
    if (!e.target.closest?.('.dxm-az')) return;
    dragging = true;
    rail.setPointerCapture?.(e.pointerId);
    bubble.classList.add('on');
    at(e);
}
function move(e) { if (dragging) at(e); }
function up() { dragging = false; bubble?.classList.remove('on'); }
function key(e) {
    if (e.target !== rail) return;
    const by = e.key === 'ArrowDown' ? 1 : e.key === 'ArrowUp' ? -1 : 0;
    if (!by) return;
    e.preventDefault();
    step(Math.max(0, Math.min(25, Number(rail.getAttribute('aria-valuenow') || 1) - 1 + by)));
}
function scrolled() { frame ||= requestAnimationFrame(() => { frame = 0; mark(); }); }
// Reading the results: the keyboard goes away, the results stay.
function dragList() { const a = document.activeElement; if (a?.type === 'search' && root.contains(a)) a.blur(); }
function enter(e) { if (e.key === 'Enter' && e.target.type === 'search') e.target.blur(); }
// No tab bar under the keyboard, and none under the select mode's own bar.
function tabbar() {
    const typing = document.activeElement?.type === 'search' && root?.contains(document.activeElement);
    const hide = choosing || !!typing;
    // Only undo what was done here: another page (an open chat) hides the tab bar for its own reasons.
    if (hide === hidTabbar) return;
    hidTabbar = hide;
    document.body.classList.toggle('m-hide-tabbar', hide);
}

export function sync(screen, focus, selecting) {
    if (!screen?.isConnected) return;
    if (screen !== root) {
        stop();
        root = screen;
        scroller = root.querySelector('.dxm-scroll');
        rail = root.querySelector('.dxm-az');
        bubble = root.querySelector('.dxm-bubble');
        root.addEventListener('pointerdown', down);
        root.addEventListener('pointermove', move);
        root.addEventListener('pointerup', up);
        root.addEventListener('pointercancel', up);
        root.addEventListener('keydown', key);
        root.addEventListener('keydown', enter);
        root.addEventListener('focusin', tabbar);
        root.addEventListener('focusout', tabbar);
        scroller.addEventListener('scroll', scrolled, { passive: true });
        scroller.addEventListener('touchmove', dragList, { passive: true });
    }
    // Searching hides the app header (about five results fit above the keyboard); selecting swaps the tab bar for the action bar.
    document.body.classList.toggle('dxm-focus', !!focus);
    choosing = !!selecting;
    tabbar();
    draw();
    requestAnimationFrame(draw); // the list may render just after its screen
}

export function top() { if (scroller) scroller.scrollTop = 0; }

export function stop() {
    if (!root) return;
    for (const [type, fn] of [['pointerdown', down], ['pointermove', move], ['pointerup', up], ['pointercancel', up], ['keydown', key], ['keydown', enter], ['focusin', tabbar], ['focusout', tabbar]]) root.removeEventListener(type, fn);
    scroller?.removeEventListener('scroll', scrolled);
    scroller?.removeEventListener('touchmove', dragList);
    document.body.classList.remove('dxm-focus');
    if (hidTabbar) document.body.classList.remove('m-hide-tabbar');
    hidTabbar = false;
    root = scroller = rail = bubble = null;
    dragging = choosing = false;
    starts = [];
}
