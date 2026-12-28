// call-wakelock.js — keeps the screen awake while a call (1:1, group or meeting room) is live.
// A phone whose screen turns off can stop the PWA's audio (iOS) or freeze the tab (Android).
// call-devices.js turns it on when the first call pipeline attaches and off when the last one leaves.
// The browser drops the lock whenever the tab is hidden, so it is taken again when the tab is visible.
(function () {
    let wanted = false;
    let sentinel = null;
    let pending = false;

    async function acquire() {
        if (!wanted || sentinel || pending || !navigator.wakeLock || document.visibilityState !== 'visible') return;
        pending = true;
        try {
            const lock = await navigator.wakeLock.request('screen');
            if (!wanted) { lock.release().catch(() => { }); return; }   // the call ended while we asked
            sentinel = lock;
            lock.addEventListener('release', () => { if (sentinel === lock) sentinel = null; });
        } catch (e) {
            // Denied (battery saver, no user activation yet): the call itself is unaffected.
            console.debug('[IPop Calls] wake lock unavailable:', e && e.name);
        } finally {
            pending = false;
        }
    }

    function set(on) {
        wanted = !!on;
        if (wanted) { acquire(); return; }
        if (sentinel) { const lock = sentinel; sentinel = null; lock.release().catch(() => { }); }
    }

    document.addEventListener('visibilitychange', () => { if (document.visibilityState === 'visible') acquire(); });

    window.ipopWakeLock = { set, held: () => !!sentinel };
})();
