// call-devices.js — the one place that knows which microphone and speaker a call uses.
// Every call path (1:1 in webrtc-audio.js, group/meeting in livekit-call.js, Meeting Rooms in
// meeting-rooms.js) attaches a "pipe" here while its media is live:
//   pipe = { input(id) → Promise<bool>, output(id) → Promise<bool>, inputDead() → bool }
// The picker, the call code and the headset hot-swap below all read and write the same selection,
// so the screen can never disagree with the audio. id null = "system default".
//
// .NET (CallState) talks to window.ipopCallDevices:
//   describe() → { inputs, outputs, inputId, outputId,    what the picker shows; routes = the native Android app's
//                  outputSupported, platform, routes }     earpiece/speaker/Bluetooth list (js/call-audio-route.js), else null
//   setInput(id) / setOutput(id) → bool                   false = the device could not be used; nothing changed
//   setRoute(idOrType) → bool                              native Android app only
//   undo() → bool                                          put back what the last automatic switch replaced
//   setNotifier(ref)                                       CallState.OnDeviceSwitched(message, canUndo) / OnDevicesChanged()
// A choice made by hand in the picker is remembered on this browser (localStorage) and applied again when the next
// call starts, if that device is still there. Automatic switches (a headset plugged in) are never remembered.
(function () {
    const STORE = 'ipop.call.audio.v1';          // { input, output, route }: what this browser last picked by hand
    const sel = { input: null, output: null };   // null = system default; the only copy of the choice
    const touched = { input: false, output: false, route: false };   // picked by hand in this call: restore() leaves it alone
    let routeSet = false;    // this call moved the native route: hand it back when the call ends
    let lastRoutes = null;   // native route list seen last, to spot a newly plugged device
    const pipes = new Set();
    let notifier = null;
    let known = null;        // { input: Map, output: Map } of the real devices seen last
    let lastSwitch = null;   // the selection an automatic switch replaced, for Undo
    let timer = 0;
    let epoch = 0;           // bumped when the last call path leaves: work started in an earlier call must not touch the next
    let chain = Promise.resolve();   // enumerate/switch steps run one at a time
    let watching = false;    // subscribed to the native route callback

    const media = () => (typeof navigator !== 'undefined' ? navigator.mediaDevices : null);
    const virtual = id => !id || id === 'default' || id === 'communications';
    const plain = label => (label || '').replace(/^default\s*-\s*/i, '');
    const outputSupported = () => typeof HTMLMediaElement !== 'undefined' && 'setSinkId' in HTMLMediaElement.prototype;
    const route = () => (window.ipopAudioRoute && window.ipopAudioRoute.supported() ? window.ipopAudioRoute : null);
    const isIos = () => typeof navigator !== 'undefined'
        && (/iP(hone|ad|od)/.test(navigator.userAgent || '') || (navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1));
    const external = type => type === 'bluetooth' || type === 'headset';

    function stored() {
        try { const v = JSON.parse(localStorage.getItem(STORE) || 'null'); return v && typeof v === 'object' ? v : {}; } catch { return {}; }
    }

    function save(patch) {
        try {
            const v = { ...stored(), ...patch };
            for (const k of Object.keys(v)) if (v[k] == null) delete v[k];
            localStorage.setItem(STORE, JSON.stringify(v));
        } catch { /* private mode / storage full: the choice just is not remembered */ }
    }

    async function enumerate() {
        const md = media();
        return md && md.enumerateDevices ? md.enumerateDevices() : [];
    }

    // ── What the picker shows ────────────────────────────────────────────────

    /// Chrome lists the OS default twice: as "default" ("Default - X") and again as X under its own id.
    /// Keep the "Default - X" entry (id ''), drop the second one, and remember its id as an alias of ''.
    function side(all, kind, fallback) {
        const items = all.filter(d => d.kind === kind && d.deviceId !== 'communications');
        const def = items.find(d => d.deviceId === 'default');
        const twin = def && /^default\s*-/i.test(def.label || '') ? plain(def.label) : null;
        const aliases = new Set();
        const list = [];
        items.forEach(d => {
            if (twin && d !== def && d.label === twin && (!d.groupId || !def.groupId || d.groupId === def.groupId)) {
                aliases.add(d.deviceId);
                return;
            }
            list.push({ id: d === def ? '' : d.deviceId, label: d.label || `${fallback} ${list.length + 1}` });
        });
        return { list, aliases };
    }

    async function describe() {
        const all = await enumerate();
        const i = side(all, 'audioinput', 'Microphone');
        const o = side(all, 'audiooutput', 'Speaker');
        const norm = (id, s) => (!id || s.aliases.has(id) ? '' : id);
        const r = route();
        const routes = r ? r.list() : null;
        const supported = outputSupported();
        return {
            inputs: i.list, outputs: o.list, inputId: norm(sel.input, i), outputId: norm(sel.output, o),
            outputSupported: supported,
            platform: routes ? 'native' : !supported && isIos() ? 'ios' : 'web',
            routes,
        };
    }

    // ── Applying a choice ────────────────────────────────────────────────────

    async function each(call) {
        let ok = true;
        for (const p of [...pipes]) {
            try { if ((await call(p)) === false) ok = false; }
            catch (e) { console.warn('[IPop Calls] device switch failed:', e); ok = false; }
        }
        return ok;
    }

    // A choice made by hand also replaces what Undo would restore. A call that ended while the switch was in
    // flight leaves the selection alone (it was already reset; the next call starts on the default).
    async function applyInput(id) {
        id = id || null;
        const ep = epoch;
        if (!(await each(p => p.input(id))) || ep !== epoch) return false;
        sel.input = id;
        lastSwitch = null;
        return true;
    }

    async function applyOutput(id) {
        id = id || null;
        const ep = epoch;
        if (!(await each(p => p.output(id))) || ep !== epoch) return false;
        sel.output = id;
        lastSwitch = null;
        return true;
    }

    /// The picker: same as apply*, and the choice is remembered on this browser for the next call.
    async function setInput(id) {
        touched.input = true;
        const ok = await applyInput(id);
        if (ok) save({ input: sel.input });
        return ok;
    }

    async function setOutput(id) {
        touched.output = true;
        const ok = await applyOutput(id);
        if (ok) save({ output: sel.output });
        return ok;
    }

    /// Native Android app: earpiece / loudspeaker / Bluetooth / headset. The phone holds the active route.
    async function setRoute(idOrType) {
        const r = route();
        if (!r) return false;
        const picked = (r.list() || []).find(x => x.id === idOrType || x.type === idOrType);
        touched.route = true;
        if (!r.set(picked ? picked.id : idOrType)) return false;
        routeSet = true;
        lastSwitch = null;
        if (picked) save({ route: picked.type });
        return true;
    }

    /// Back to the system default: a new call starts on the system devices, then restore() applies the remembered ones.
    function reset() {
        sel.input = null;
        sel.output = null;
        lastSwitch = null;
        touched.input = touched.output = touched.route = false;
    }

    /// A call began: use what this browser picked last time, if it is still plugged in. Never over a choice made
    /// since, and never over a headset the phone already moved to by itself.
    async function restore() {
        if (!pipes.size) return;
        const ep = epoch, want = stored();
        const alive = () => pipes.size > 0 && ep === epoch;
        if (want.input && sel.input === null && !touched.input && known && known.input.has(want.input)) await applyInput(want.input);
        if (alive() && want.output && sel.output === null && !touched.output && outputSupported() && known && known.output.has(want.output)) await applyOutput(want.output);
        const r = route();
        if (r && want.route) setTimeout(() => { if (alive()) restoreRoute(r, want.route); }, 800);   // after the app's own call-start routing
    }

    function restoreRoute(r, type) {
        if (touched.route) return;
        const list = r.list() || [];
        const target = list.find(x => x.type === type), now = list.find(x => x.active);
        if (!target || target.active) return;
        if (!external(type) && now && external(now.type)) return;   // the phone chose a headset: keep it
        if (r.set(target.id)) routeSet = true;
    }

    // ── Pipes (a call's media is live) ───────────────────────────────────────

    function attach(pipe) {
        pipes.add(pipe);
        const first = pipes.size === 1;
        chain = chain.then(remember).then(() => first && restore()).catch(() => { });
        if (!first) return;
        if (window.ipopWakeLock) window.ipopWakeLock.set(true);
        const r = route();
        if (r) { lastRoutes = r.list(); if (!watching) { watching = true; r.onChange(onRoutes); } }
    }

    /// keep = true when the call goes on (media rebuilt, upgraded to a group call): the choice stays.
    function detach(pipe, keep) {
        pipes.delete(pipe);
        if (pipes.size) return;
        epoch++;
        known = null;
        if (window.ipopWakeLock) window.ipopWakeLock.set(false);
        if (keep) return;
        reset();
        if (routeSet && route()) route().reset();   // the app also does this at callEnded; a Meeting Room has no such call
        routeSet = false;
    }

    // ── Headset plugged in / pulled out mid-call ─────────────────────────────

    function realDevices(all) {
        const pick = kind => new Map(all.filter(d => d.kind === kind && !virtual(d.deviceId)).map(d => [d.deviceId, d]));
        return { input: pick('audioinput'), output: pick('audiooutput') };
    }

    async function remember() {
        try { known = realDevices(await enumerate()); } catch { known = null; }
    }

    function tell(message, canUndo) {
        if (notifier) notifier.invokeMethodAsync('OnDeviceSwitched', message, canUndo).catch(() => { });
    }

    /// A new device appeared: move to it (microphone, and speaker where the browser can). One the call
    /// was using disappeared: fall back to the default. The call itself is never interrupted.
    async function swap() {
        if (!pipes.size) return;
        const ep = epoch;
        const live = () => pipes.size > 0 && ep === epoch;   // the call can end during any await below
        const all = await enumerate();
        if (!live()) return;
        const now = realDevices(all);
        const before = known;
        known = now;
        if (!before || before.input.size + before.output.size === 0) return;   // nothing to compare with yet

        const fresh = kind => [...now[kind].keys()].filter(id => !before[kind].has(id));
        const dead = [...pipes].some(p => p.inputDead && p.inputDead());
        const canOut = outputSupported() && [...pipes].some(p => p.output);
        const addedIn = fresh('input'), addedOut = fresh('output');
        let nextIn, nextOut, fellBack = false;
        if (addedIn.length) nextIn = addedIn[addedIn.length - 1];
        if (addedOut.length && canOut) nextOut = addedOut[addedOut.length - 1];
        if (nextIn === undefined && (dead || (sel.input && !now.input.has(sel.input)))) { nextIn = null; fellBack = true; }
        if (nextOut === undefined && sel.output && !now.output.has(sel.output)) { nextOut = null; fellBack = true; }
        if (nextIn === sel.input && !dead) nextIn = undefined;
        if (nextOut === sel.output) nextOut = undefined;
        if (nextIn === undefined && nextOut === undefined) return;

        const prev = { input: sel.input, output: sel.output };
        const kindOf = { input: 'audioinput', output: 'audiooutput' };
        const named = (side, id, fallback) => {
            const d = id ? now[side].get(id) : all.find(x => x.kind === kindOf[side] && x.deviceId === 'default');
            return plain(d && d.label) || fallback;
        };
        let label = '';
        if (nextOut !== undefined && await applyOutput(nextOut)) label = named('output', nextOut, 'the default speaker');
        if (!live()) return;
        if (nextIn !== undefined && await applyInput(nextIn)) label = named('input', nextIn, 'the default microphone');
        if (!label || !live()) return;
        if (route()) {   // the native app tells about the route itself (onRoutes): one toast, one Undo for both
            lastSwitch = fellBack ? lastSwitch : { ...(lastSwitch || {}), ...prev };
            return;
        }
        lastSwitch = fellBack ? null : prev;
        tell(`Switched to ${label}`, !fellBack);
    }

    function scheduleSwap() {
        clearTimeout(timer);
        timer = setTimeout(() => { chain = chain.then(swap).catch(e => console.warn('[IPop Calls] hot-swap failed:', e)); }, 350);
    }

    /// The native app moved the route: a device was plugged in (it selects it, like a phone call) or pulled out.
    function onRoutes(routes) {
        const before = lastRoutes;
        lastRoutes = routes;
        if (!pipes.size) return;
        if (notifier) notifier.invokeMethodAsync('OnDevicesChanged').catch(() => { });
        if (!before) return;
        const was = before.find(x => x.active), now = routes.find(x => x.active);
        const added = routes.find(x => !before.some(b => b.id === x.id));
        const lost = was && !routes.some(x => x.id === was.id);
        if (!now || !((added && added.id === now.id) || lost)) return;   // a route picked by hand changes nothing new
        lastSwitch = lost ? null : { ...(lastSwitch || {}), route: was ? was.id : null };
        tell(`Switched to ${now.label}`, !lost && !!was);
    }

    /// Undo on the "Switched to …" toast.
    async function undo() {
        const prev = lastSwitch;
        lastSwitch = null;
        if (!prev) return false;
        let ok = true;
        if (prev.input !== undefined && prev.input !== sel.input) ok = (await applyInput(prev.input)) && ok;
        if (prev.output !== undefined && prev.output !== sel.output) ok = (await applyOutput(prev.output)) && ok;
        if (prev.route && route()) { ok = route().set(prev.route) && ok; routeSet = true; }
        return ok;
    }

    const md = media();
    if (md && md.addEventListener) md.addEventListener('devicechange', () => { if (pipes.size) scheduleSwap(); });

    window.ipopCallDevices = {
        describe, setInput, setOutput, setRoute, undo, reset, attach, detach,
        selected: () => ({ input: sel.input, output: sel.output }),
        setNotifier: ref => { notifier = ref; },
        outputSupported,
        attached: () => pipes.size,
    };
})();
