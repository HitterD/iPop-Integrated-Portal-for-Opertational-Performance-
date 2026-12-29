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
// Every call starts on the computer's default microphone and speaker (owner decision 2026-12-29) and follows that default
// while it runs. A choice made by hand lasts for that call only. A call moves by itself to a headset that is plugged in and
// when the default is changed; a monitor or dock never takes the sound. Only the Android app's route is remembered.
(function () {
    const STORE = 'ipop.call.audio.v1';          // { route }: the Android app's route picked last (meeting-audio.js keeps .sound here)
    const sel = { input: null, output: null };   // null = system default; the only copy of the choice
    const touched = { input: false, output: false, route: false };   // picked by hand in this call: restore() leaves it alone
    let routeSet = false;    // this call moved the native route: hand it back when the call ends
    let lastRoutes = null;   // native route list seen last, to spot a newly plugged device
    const pipes = new Set();
    let notifier = null;
    let known = null;        // the devices seen last, see scan()
    const arrived = new Map();   // device id → when it was plugged in: Windows often makes a new device the default a moment later
    const JUST_NOW = 6000;
    const refused = new Map();   // device id → until when: Undo took the call off it, so Windows making it the default a moment later is ignored
    let previewing = false;  // the prep screen shows the pickers: no call yet, but the choice belongs to the meeting about to start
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

    // Older versions remembered the microphone and speaker here: a stale one kept someone silent (2026-12-29).
    if ('input' in stored() || 'output' in stored()) save({ input: null, output: null });

    // A headset may take a running call; a monitor, dock or webcam may not. Only the name tells them apart.
    const SCREEN = /\b(hdmi|display ?port|monitor|nvidia|displaylink|display audio|thunderbolt|dock(ing)?|tv)\b|intel\(r\) display|amd high definition|realtek usb|usb ?2\.0 audio/i;
    const HEADSET = /head(set|phone)|ear(phone|bud|piece)|airpods|\bbuds|hands-?free|jabra|plantronics|\bpoly\b|bluetooth|\bbt\b|\bw[hf]-\d/i;
    const BUILT_IN = /built-?in|internal|\barray\b|realtek|conexant|synaptics|cirrus|smart sound|high definition audio/i;
    const isHeadset = (d, all) => !SCREEN.test(d.label || '') && (HEADSET.test(d.label || '')
        || (!!d.groupId && all.some(o => o.groupId === d.groupId && HEADSET.test(o.label || '') && !SCREEN.test(o.label || ''))));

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

    /// The picker: same as apply*, and the choice wins over the default until this call ends.
    async function setInput(id) {
        touched.input = true;
        const ok = await applyInput(id);
        return ok;
    }

    async function setOutput(id) {
        touched.output = true;
        const ok = await applyOutput(id);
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

    /// Back to the system default, where every new call starts.
    function reset() {
        sel.input = null;
        sel.output = null;
        lastSwitch = null;
        refused.clear();
        touched.input = touched.output = touched.route = false;
    }

    /// A call began in the Android app: the route picked last time, never over a headset the phone already moved to.
    function restore() {
        const ep = epoch, want = stored(), r = route();
        // after the app's own call-start routing; r.restore never overrides a headset
        if (r && want.route) setTimeout(() => { if (pipes.size && ep === epoch && !touched.route && r.restore(want.route)) routeSet = true; }, 800);
    }

    /// The prep screen opens (true) / closes (false): the pickers follow plugged devices, and a choice nobody joined with is dropped.
    function preview(on) {
        previewing = !!on;
        if (!on && !pipes.size) reset();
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
        if (keep || previewing) return;   // previewing: the choice was made for the meeting about to start
        reset();
        if (routeSet && route()) route().reset();   // the app also does this at callEnded; a Meeting Room has no such call
        routeSet = false;
    }

    // ── Headset plugged in / pulled out mid-call ─────────────────────────────

    /// The real devices by side, and which one the system default is: Chrome lists it as "default" (same group and name as the
    /// real one), other browsers list it first.
    function scan(all) {
        const out = { all, input: new Map(), output: new Map(), def: {} };
        for (const [side, kind] of [['input', 'audioinput'], ['output', 'audiooutput']]) {
            const items = all.filter(d => d.kind === kind), real = items.filter(d => !virtual(d.deviceId));
            real.forEach(d => out[side].set(d.deviceId, d));
            const entry = items.find(d => d.deviceId === 'default');
            const twin = entry ? real.find(d => d.label === plain(entry.label) && (!d.groupId || !entry.groupId || d.groupId === entry.groupId))
                || real.find(d => d.groupId && d.groupId === entry.groupId) : real[0];
            out.def[side] = twin ? twin.deviceId : null;
        }
        return out;
    }

    /// What is there now is the starting point for the next change. Called again once the microphone is allowed: before that
    /// the browser hides the devices.
    async function remember() {
        try { known = scan(await enumerate()); } catch { known = null; }
    }

    function tell(message, canUndo) {
        if (notifier) notifier.invokeMethodAsync('OnDeviceSwitched', message, canUndo).catch(() => { });
    }

    /// Where one side of the call goes after a change: { id } (null = the default), { id, again } to open the default anew,
    /// or null to stay.
    function decide(side, before, now, dead) {
        const cur = sel[side], added = [...now[side].keys()].filter(id => !before[side].has(id));
        added.forEach(id => arrived.set(id, Date.now()));
        const headset = added.filter(id => route() || isHeadset(now[side].get(id), now.all)).pop();
        if (headset) return { id: headset };

        const def = now.def[side], was = before.def[side], gone = !!cur && !now[side].has(cur);
        const home = () => {   // back on the default, unless that is a monitor and the computer has its own
            const own = def && SCREEN.test(now[side].get(def).label || '')
                ? [...now[side].values()].find(d => BUILT_IN.test(d.label || '') && !SCREEN.test(d.label || '')) : null;
            return own ? own.deviceId : null;
        };
        if (gone || dead) { touched[side] = false; return { id: home(), again: true }; }
        if (!def || !was || def === was || touched[side]) return null;
        if (def === cur) return null;                       // the default came to where the call already is
        if (cur === null && !now[side].has(was)) return { id: home(), again: true };
        if (Date.now() < (refused.get(def) || 0)) return cur === null ? { id: was, quiet: true } : null;
        const intruder = Date.now() - (arrived.get(def) || 0) < JUST_NOW && !isHeadset(now[side].get(def), now.all);
        if (intruder) return cur === null ? { id: was, quiet: true } : null;   // a monitor made itself the default: stay
        return { id: null, again: true };                   // the person changed the default: follow it
    }

    /// Devices changed during a call. The call itself is never interrupted.
    async function swap() {
        if (!pipes.size) return;
        const ep = epoch;
        const live = () => pipes.size > 0 && ep === epoch;   // the call can end during any await below
        const all = await enumerate();
        if (!live()) return;
        const now = scan(all);
        const before = known;
        known = now;
        if (!before || before.input.size + before.output.size === 0) return;   // nothing to compare with yet

        const dead = [...pipes].some(p => p.inputDead && p.inputDead());
        const canOut = outputSupported() && [...pipes].some(p => p.output);
        const toIn = decide('input', before, now, dead), toOut = canOut ? decide('output', before, now, false) : null;
        const move = (to, cur) => (to && (to.again || to.id !== cur) ? to.id : undefined);
        const nextIn = move(toIn, sel.input), nextOut = move(toOut, sel.output);
        const fellBack = !!((toIn && toIn.again) || (toOut && toOut.again));
        const quiet = [toIn, toOut].every(t => !t || t.quiet);
        if (nextIn === undefined && nextOut === undefined) return;

        // Undo goes to the device itself: by then Windows may have made the headset the default.
        const undoTo = side => sel[side] || (before.def[side] !== now.def[side] && now[side].has(before.def[side]) ? before.def[side] : null);
        const prev = { input: undoTo('input'), output: undoTo('output') };
        const kindOf = { input: 'audioinput', output: 'audiooutput' };
        const named = (side, id, fallback) => {
            const d = id ? now[side].get(id) : all.find(x => x.kind === kindOf[side] && x.deviceId === 'default');
            return plain(d && d.label) || fallback;
        };
        let label = '';
        if (nextOut !== undefined && await applyOutput(nextOut)) label = named('output', nextOut, 'the default speaker');
        if (!live()) return;
        if (nextIn !== undefined && await applyInput(nextIn)) label = named('input', nextIn, 'the default microphone');
        if (!label || !live() || quiet) return;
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
        const c = window.ipopAudioRoute.change(before, routes);
        if (!c) return;   // a route picked by hand changes nothing new
        lastSwitch = c.canUndo ? { ...(lastSwitch || {}), route: c.wasId } : null;
        tell(`Switched to ${c.label}`, c.canUndo);
    }

    /// Undo on the "Switched to …" toast.
    async function undo() {
        const prev = lastSwitch;
        lastSwitch = null;
        if (!prev) return false;
        let ok = true;
        for (const id of [sel.input, sel.output]) if (id) refused.set(id, Date.now() + JUST_NOW);
        if (prev.input !== undefined && prev.input !== sel.input) ok = (await applyInput(prev.input)) && ok;
        if (prev.output !== undefined && prev.output !== sel.output) ok = (await applyOutput(prev.output)) && ok;
        if (prev.route && route()) { ok = route().set(prev.route) && ok; routeSet = true; }
        return ok;
    }

    const md = media();
    if (md && md.addEventListener) md.addEventListener('devicechange', () => {
        if (pipes.size) scheduleSwap();
        else if (previewing) void previewChanged();
    });

    /// Prep screen: a picked device that was pulled out is no longer the choice; the pickers read the list again.
    async function previewChanged() {
        const now = scan(await enumerate().catch(() => []));
        for (const side of ['input', 'output']) if (sel[side] && !now[side].has(sel[side])) { sel[side] = null; touched[side] = false; }
        if (notifier) notifier.invokeMethodAsync('OnDevicesChanged').catch(() => { });
    }

    /// The id a LiveKit room needs for the system default: Chrome has a "default" device, Firefox and Safari list the default
    /// first ('' where the browser shows no devices yet, and always for a speaker there).
    async function defaultId(kind) {
        const items = (await enumerate()).filter(d => d.kind === kind);
        if (items.some(d => d.deviceId === 'default')) return 'default';
        return kind === 'audioinput' && items[0] ? items[0].deviceId : '';
    }

    /// Group calls and Meeting Rooms: move a LiveKit room to a device (null = the default). False = it could not be used.
    async function moveRoom(room, kind, id) {
        const target = id || await defaultId(kind);
        if (!target && kind === 'audioinput') return true;   // no microphone allowed yet: nothing is open
        return (await room.switchActiveDevice(kind, target)) !== false;
    }

    window.ipopCallDevices = {
        describe, setInput, setOutput, setRoute, undo, reset, attach, detach, preview, moveRoom,
        refresh: () => { chain = chain.then(remember).catch(() => { }); return chain; },
        selected: () => ({ input: sel.input, output: sel.output }),
        setNotifier: ref => { notifier = ref; },
        outputSupported,
        attached: () => pipes.size,
        routePicked: () => touched.route,   // a speaker route chosen by hand in this call (webrtc-video-devices.js leaves it alone)
    };
})();
