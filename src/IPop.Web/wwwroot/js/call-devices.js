// call-devices.js — the one place that knows which microphone and speaker a call uses.
// Every call path (1:1 in webrtc-audio.js, group/meeting in livekit-call.js, Meeting Rooms in
// meeting-rooms.js) attaches a "pipe" here while its media is live:
//   pipe = { input(id) → Promise<bool>, output(id) → Promise<bool>, inputDead() → bool }
// The picker, the call code and the headset hot-swap below all read and write the same selection,
// so the screen can never disagree with the audio. id null = "system default".
//
// .NET (CallState) talks to window.ipopCallDevices:
//   describe() → { inputs, outputs, inputId, outputId }   what the picker shows
//   setInput(id) / setOutput(id) → bool                   false = the device could not be used; nothing changed
//   undo() → bool                                          put back what the last automatic switch replaced
//   setNotifier(ref)                                       CallState.OnDeviceSwitched(message, canUndo)
(function () {
    const sel = { input: null, output: null };   // null = system default; the only copy of the choice
    const pipes = new Set();
    let notifier = null;
    let known = null;        // { input: Map, output: Map } of the real devices seen last
    let lastSwitch = null;   // the selection an automatic switch replaced, for Undo
    let timer = 0;
    let epoch = 0;           // bumped when the last call path leaves: work started in an earlier call must not touch the next
    let chain = Promise.resolve();   // enumerate/switch steps run one at a time

    const media = () => (typeof navigator !== 'undefined' ? navigator.mediaDevices : null);
    const virtual = id => !id || id === 'default' || id === 'communications';
    const plain = label => (label || '').replace(/^default\s*-\s*/i, '');
    const outputSupported = () => typeof HTMLMediaElement !== 'undefined' && 'setSinkId' in HTMLMediaElement.prototype;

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
        return { inputs: i.list, outputs: o.list, inputId: norm(sel.input, i), outputId: norm(sel.output, o) };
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
    async function setInput(id) {
        id = id || null;
        const ep = epoch;
        if (!(await each(p => p.input(id))) || ep !== epoch) return false;
        sel.input = id;
        lastSwitch = null;
        return true;
    }

    async function setOutput(id) {
        id = id || null;
        const ep = epoch;
        if (!(await each(p => p.output(id))) || ep !== epoch) return false;
        sel.output = id;
        lastSwitch = null;
        return true;
    }

    /// Back to the system default: a new call never inherits the last call's microphone or speaker.
    function reset() {
        sel.input = null;
        sel.output = null;
        lastSwitch = null;
    }

    // ── Pipes (a call's media is live) ───────────────────────────────────────

    function attach(pipe) {
        pipes.add(pipe);
        chain = chain.then(remember).catch(() => { });
        if (pipes.size === 1 && window.ipopWakeLock) window.ipopWakeLock.set(true);
    }

    /// keep = true when the call goes on (media rebuilt, upgraded to a group call): the choice stays.
    function detach(pipe, keep) {
        pipes.delete(pipe);
        if (pipes.size) return;
        epoch++;
        known = null;
        if (window.ipopWakeLock) window.ipopWakeLock.set(false);
        if (!keep) reset();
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
        if (nextOut !== undefined && await setOutput(nextOut)) label = named('output', nextOut, 'the default speaker');
        if (!live()) return;
        if (nextIn !== undefined && await setInput(nextIn)) label = named('input', nextIn, 'the default microphone');
        if (!label || !live()) return;
        lastSwitch = fellBack ? null : prev;
        tell(`Switched to ${label}`, !fellBack);
    }

    function scheduleSwap() {
        clearTimeout(timer);
        timer = setTimeout(() => { chain = chain.then(swap).catch(e => console.warn('[IPop Calls] hot-swap failed:', e)); }, 350);
    }

    /// Undo on the "Switched to …" toast.
    async function undo() {
        const prev = lastSwitch;
        lastSwitch = null;
        if (!prev) return false;
        let ok = true;
        if (prev.input !== sel.input) ok = (await setInput(prev.input)) && ok;
        if (prev.output !== sel.output) ok = (await setOutput(prev.output)) && ok;
        return ok;
    }

    const md = media();
    if (md && md.addEventListener) md.addEventListener('devicechange', () => { if (pipes.size) scheduleSwap(); });

    window.ipopCallDevices = {
        describe, setInput, setOutput, undo, reset, attach, detach,
        selected: () => ({ input: sel.input, output: sel.output }),
        setNotifier: ref => { notifier = ref; },
        outputSupported,
        attached: () => pipes.size,
    };
})();
