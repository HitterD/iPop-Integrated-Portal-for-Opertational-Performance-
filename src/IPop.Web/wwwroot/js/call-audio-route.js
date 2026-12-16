// call-audio-route.js — where call sound plays in the native Android app (android/native 2.1.0+):
// earpiece | speaker | bluetooth | headset. Feature-detected, so a browser, the PWA and an older app
// all see supported() === false and nothing here is ever called.
//
// The phone itself owns the active route (the OS can change it too). This file only reads and sets it
// through window.iPopAndroid; the remembered choice is kept in js/call-devices.js with the rest.
//   list()  → [{ id, type, label, active }] | null     what the phone offers right now
//   set(idOrType) → bool                                 false = not available, or the OS refused
//   reset()                                              give audio back to the system (end of call)
//   onChange(fn) → unsubscribe                           fn(routes) when a device is plugged / pulled or the route moves
(function () {
    const bridge = () => {
        const b = window.iPopAndroid;
        return b && typeof b.getAudioRoutes === 'function' ? b : null;
    };

    function parse(raw) {
        try {
            const v = typeof raw === 'string' ? JSON.parse(raw) : raw;
            if (!Array.isArray(v)) return null;
            return v.filter(r => r && r.id && r.type)
                .map(r => ({ id: String(r.id), type: String(r.type), label: String(r.label || ''), active: !!r.active }));
        } catch { return null; }
    }

    const listeners = new Set();
    let hooked = false;

    function fire(raw) {
        const routes = parse(raw);
        if (!routes) return;
        for (const fn of [...listeners]) { try { fn(routes); } catch { /* one listener must not stop the rest */ } }
    }

    /// The app calls window.ipopNative.onAudioRoutesChanged(routes). native-app.js may already fan that out
    /// (onAudioRoutes); if it does not, wrap the callback so both keep working.
    function hook() {
        if (hooked) return;
        const n = window.ipopNative;
        if (!n) return;
        hooked = true;
        if (typeof n.onAudioRoutes === 'function') { n.onAudioRoutes(fire); return; }
        const prev = n.onAudioRoutesChanged;
        n.onAudioRoutesChanged = routes => {
            if (typeof prev === 'function') { try { prev.call(n, routes); } catch { /* ignore */ } }
            fire(routes);
        };
    }

    const external = type => type === 'bluetooth' || type === 'headset';
    /// One name for a route in the menu and in the "Switched to …" toast (the phone's own labels vary).
    const nameOf = r => r.type === 'earpiece' ? 'Earpiece' : r.type === 'speaker' ? 'Speaker'
        : r.label || (r.type === 'bluetooth' ? 'Bluetooth' : 'Headset');

    window.ipopAudioRoute = {
        supported: () => !!bridge(),
        list() {
            const b = bridge();
            if (!b) return null;
            try { return parse(b.getAudioRoutes()); } catch { return null; }
        },
        set(idOrType) {
            const b = bridge();
            if (!b || typeof b.setAudioRoute !== 'function') return false;
            try { return !!b.setAudioRoute(String(idOrType)); } catch { return false; }
        },
        reset() {
            const b = bridge();
            if (b && typeof b.resetAudioRoute === 'function') { try { b.resetAudioRoute(); } catch { /* ignore */ } }
        },
        /// What changed between two route lists, when the phone did it by itself (a device plugged in and selected, or the
        /// active one pulled out): { label, canUndo, wasId } | null. A route picked by hand adds nothing new, so it is null.
        change(before, routes) {
            const was = before.find(x => x.active), now = routes.find(x => x.active);
            const added = routes.find(x => !before.some(b => b.id === x.id));
            const lost = !!was && !routes.some(x => x.id === was.id);
            if (!now || !((added && added.id === now.id) || lost)) return null;
            return { label: nameOf(now), canUndo: !lost && !!was, wasId: was ? was.id : null };
        },
        /// Put a remembered route back, unless it is already active or the phone moved to a headset (that stays).
        restore(type) {
            const list = this.list() || [];
            const target = list.find(x => x.type === type), now = list.find(x => x.active);
            if (!target || target.active) return false;
            if (!external(type) && now && external(now.type)) return false;
            return this.set(target.id);
        },
        onChange(fn) {
            hook();
            listeners.add(fn);
            return () => listeners.delete(fn);
        },
    };
})();
