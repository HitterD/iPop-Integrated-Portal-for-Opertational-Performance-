// Group calls over the LiveKit SFU, audio only. .NET (CallState) drives it through
// window.ipopGroupCall and receives state back through a DotNetObjectReference:
//   OnGroupConnectionState(state)   "connecting" | "connected" | "reconnecting" | "disconnected" | "failed"
//   OnGroupParticipants(list)       [{ identity, name, speaking, muted, level, isLocal }] (throttled ~150 ms)
//   OnGroupError(message)
// 1:1 calls stay on the P2P path in webrtc-audio.js.
(function () {
    const LK = () => window.LivekitClient;
    let room = null;
    let mic = null;
    let dotnet = null;
    let audioHost = null;
    // Which microphone/speaker is in use lives in call-devices.js, shared with 1:1 calls and Meeting Rooms.
    // If call-devices.js failed to load the call still works, on the system default devices.
    const NO_DEVICES = {
        reset() { }, attach() { }, detach() { }, selected: () => ({ input: null, output: null }),
        outputSupported: () => typeof HTMLMediaElement !== 'undefined' && 'setSinkId' in HTMLMediaElement.prototype
    };
    const devices = () => window.ipopCallDevices || NO_DEVICES;
    let unlock = null;   // the browser blocks the sound: a click anywhere turns it on
    let reportTimer = null;
    let levelTimer = null;
    let lastReport = '';
    // Each join() takes a ticket; leave() and every newer join() invalidate older ones. A join that
    // finishes connecting after it was superseded disconnects its own Room instead of leaving a
    // second, orphaned connection (double audio) behind.
    let ticket = 0;

    const pipe = {
        input: id => setInputDevice(id),
        output: id => setOutputDevice(id),
        inputDead: () => !!mic && !!mic.mediaStreamTrack && mic.mediaStreamTrack.readyState === 'ended',
    };

    function log(...a) { console.debug('[IPop GroupCall]', ...a); }

    /// On https the page cannot open ws:// (mixed content) and the LAN address may not be
    /// reachable: use the page host, where the reverse proxy forwards /rtc to LiveKit.
    function resolveUrl(url) {
        if (location.protocol === 'https:') return 'wss://' + location.host;
        return url;
    }

    function host() {
        if (audioHost && document.body.contains(audioHost)) return audioHost;
        audioHost = document.createElement('div');
        audioHost.id = 'ipop-groupcall-audio';
        audioHost.hidden = true;
        document.body.appendChild(audioHost);
        return audioHost;
    }

    function attach(track, _pub, participant) {
        if (track.kind !== 'audio') return;
        const el = track.attach();
        el.dataset.identity = participant?.identity || '';
        el.autoplay = true;
        const out = devices().selected().output;
        if (out && typeof el.setSinkId === 'function') el.setSinkId(out).catch(() => { });
        host().appendChild(el);
        schedule();
    }

    function detach(track) {
        track.detach().forEach(el => el.remove());
        schedule();
    }

    function snapshot() {
        if (!room) return [];
        const list = [];
        const lp = room.localParticipant;
        list.push({
            identity: lp.identity, name: lp.name || lp.identity, isLocal: true,
            speaking: !!lp.isSpeaking, muted: !lp.isMicrophoneEnabled, level: Math.round((lp.audioLevel || 0) * 100) / 100,
        });
        room.remoteParticipants.forEach(p => {
            const pub = p.getTrackPublication?.(LK().Track.Source.Microphone);
            list.push({
                identity: p.identity, name: p.name || p.identity, isLocal: false,
                speaking: !!p.isSpeaking, muted: pub ? !!pub.isMuted : true,
                level: Math.round((p.audioLevel || 0) * 100) / 100,
            });
        });
        return list;
    }

    // Participants/speakers are pushed at most every 150 ms, and only when something changed.
    function schedule() {
        if (reportTimer) return;
        reportTimer = setTimeout(() => {
            reportTimer = null;
            if (!dotnet || !room) return;
            const list = snapshot();
            const key = JSON.stringify(list.map(p => [p.identity, p.speaking, p.muted, Math.round(p.level * 10)]));
            if (key === lastReport) return;
            lastReport = key;
            dotnet.invokeMethodAsync('OnGroupParticipants', list).catch(() => { });
        }, 150);
    }

    function state(s) {
        log('state', s);
        if (dotnet) dotnet.invokeMethodAsync('OnGroupConnectionState', s).catch(() => { });
    }

    let lastError = '';
    function error(msg) {
        lastError = msg;
        if (dotnet) dotnet.invokeMethodAsync('OnGroupError', msg).catch(() => { });
    }

    const SOUND_BLOCKED = 'Click anywhere on the page to turn on call audio.';
    function soundBlocked(r) {
        if (unlock) return;
        error(SOUND_BLOCKED);
        window.ipopClientError?.audio?.('group-play', 'NotAllowedError');
        unlock = () => { r.startAudio().then(() => dropUnlock(true)).catch(() => { }); };
        for (const type of ['click', 'keydown']) document.addEventListener(type, unlock, true);
    }
    function dropUnlock(tell) {
        if (!unlock) return;
        for (const type of ['click', 'keydown']) document.removeEventListener(type, unlock, true);
        unlock = null;
        if (tell && lastError === SOUND_BLOCKED) error('');   // the line goes away with the problem
    }

    function micError(e) {
        const n = e?.name || '';
        window.ipopClientError?.audio?.('group-mic', n);
        if (n === 'NotAllowedError' || n === 'SecurityError') return 'Microphone access was denied. Allow the microphone in your browser to talk.';
        if (n === 'NotFoundError' || n === 'OverconstrainedError') return 'No microphone found. You can only listen.';
        if (n === 'NotReadableError') return 'The microphone is being used by another app.';
        return 'The microphone can\'t be used: ' + (e?.message || n);
    }

    /// Drops the media of this room. The device choice survives (a rejoin keeps it).
    async function teardown() {
        ticket++;
        clearTimeout(reportTimer); reportTimer = null;
        clearInterval(levelTimer); levelTimer = null;
        lastReport = '';
        const prev = room;
        room = null;
        dropUnlock(false);
        if (mic) { try { mic.stop(); } catch { } mic = null; }
        if (prev) { try { await prev.disconnect(); } catch { } }
        if (audioHost) { audioHost.querySelectorAll('audio').forEach(a => a.remove()); }
    }

    /// The call is over: also forget the device choice and let the screen sleep again.
    async function leave() {
        await teardown();
        devices().detach(pipe, false);
    }

    async function join(url, token, dotnetRef) {
        await teardown();
        const inputDeviceId = devices().selected().input;
        const mine = ++ticket;
        dotnet = dotnetRef;
        const lk = LK();
        if (!lk?.Room) { error('The group media client isn\'t available.'); state('failed'); return false; }
        const target = resolveUrl(url);
        const next = new lk.Room({
            adaptiveStream: false,
            dynacast: false,
            audioCaptureDefaults: { echoCancellation: true, noiseSuppression: true, autoGainControl: true, deviceId: inputDeviceId || undefined },
        });
        const E = lk.RoomEvent;
        next.on(E.TrackSubscribed, attach)
            .on(E.TrackUnsubscribed, detach)
            .on(E.ParticipantConnected, schedule)
            .on(E.ParticipantDisconnected, schedule)
            .on(E.TrackMuted, schedule)
            .on(E.TrackUnmuted, schedule)
            .on(E.ActiveSpeakersChanged, schedule)
            .on(E.LocalTrackPublished, schedule)
            .on(E.Reconnecting, () => state('reconnecting'))
            .on(E.SignalReconnecting, () => state('reconnecting'))
            .on(E.Reconnected, () => { state('connected'); schedule(); })
            .on(E.AudioPlaybackStatusChanged, () => {
                // LiveKit says "fine" as soon as one person plays; people who joined before the click may still be silent.
                const silent = !!audioHost && [...audioHost.querySelectorAll('audio')].some(a => a.paused);
                if (next.canPlaybackAudio && !silent) dropUnlock(true); else if (mine === ticket) soundBlocked(next);
            })
            .on(E.Disconnected, reason => {
                if (room !== next) return;
                log('disconnected', reason);
                void teardown();
                devices().detach(pipe, true);   // the host may rejoin: keep the choice
                state('disconnected');
            });

        state('connecting');
        try {
            await next.connect(target, token, { autoSubscribe: true });
            if (mine !== ticket) {   // left, or another join started, while this one connected
                try { await next.disconnect(); } catch { }
                return false;
            }
        } catch (e) {
            log('connect failed', target, e);
            try { await next.disconnect(); } catch { }
            error('Couldn\'t connect to the media server (' + target + '): ' + (e?.message || e));
            state('failed');
            return false;
        }
        room = next;
        state('connected');
        try { await next.startAudio(); } catch { }

        try {
            const track = await lk.createLocalAudioTrack({ echoCancellation: true, noiseSuppression: true, autoGainControl: true, deviceId: inputDeviceId || undefined });
            if (mine !== ticket) { try { track.stop(); } catch { } return false; }   // left during the mic prompt
            mic = track;
            await next.localParticipant.publishTrack(mic, { source: lk.Track.Source.Microphone, dtx: true, red: true });
        } catch (e) {
            log('mic failed', e);
            mic = null;
            error(micError(e));
        }
        devices().attach(pipe);   // also when listen-only: the speaker can still change
        // audioLevel changes without events: poll it for the speaking meters.
        levelTimer = setInterval(schedule, 200);
        schedule();
        return true;
    }

    async function setMuted(muted) {
        if (!room) return;
        try { await room.localParticipant.setMicrophoneEnabled(!muted); if (!muted) devices().refresh?.(); } catch (e) { error(micError(e)); }
        schedule();
    }

    // Called by call-devices.js (picker, headset hot-swap): true = applied, false = the device couldn't be used.
    async function setInputDevice(id) {
        if (!room) return true;
        try { return await devices().moveRoom(room, 'audioinput', id); }
        catch (e) { log('input switch failed', e); return false; }
    }

    async function setOutputDevice(id) {
        if (!room) return true;
        try {
            if (!(await devices().moveRoom(room, 'audiooutput', id))) return false;
            const els = audioHost ? [...audioHost.querySelectorAll('audio')] : [];
            await Promise.all(els.filter(a => a.setSinkId).map(a => a.setSinkId(id || '')));
            return true;
        } catch (e) { log('output switch failed', e); return false; }
    }

    function isConnected() { return !!room; }

    window.ipopGroupCall = { join, leave, setMuted, isConnected, resolveUrl };
})();
