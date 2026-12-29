// webrtc-audio.js — 1:1 voice calls (peer-to-peer WebRTC over STUN/TURN) + call tones for IPop.
// .NET drives it through window.ipopAudio; state flows back via the CallState DotNetObjectReference:
//   OnOfferGenerated / OnAnswerGenerated / OnIceCandidateGenerated — signaling to relay over SignalR
//   OnConnectionStateChanged("connecting" | "connected" | "reconnecting" | "failed")
//   OnWebRtcError(message) — shown in the call overlay
// Levels are written straight to the DOM (no interop per frame): any element with
// data-meter="local" | "remote" | "test" gets the CSS variable --level (0..1), and
// .avatar-local-speaker / .avatar-remote-speaker get .speaking while that side talks.
(function () {
    let audioCtx = null;

    let peerConnection = null;
    let localStream = null;
    let remoteAudioEl = null;
    let dotNetRef = null;
    let currentCallId = null;
    let isCallerSide = false;
    let connectTimer = null;
    let restartAttempts = 0;
    let restartTimer = null;

    // Which microphone/speaker the call uses lives in call-devices.js (shared with group calls and
    // Meeting Rooms); this file only applies it.
    // If call-devices.js failed to load the call still works, on the system default devices.
    const NO_DEVICES = {
        reset() { }, attach() { }, detach() { }, selected: () => ({ input: null, output: null }),
        outputSupported: () => typeof HTMLMediaElement !== 'undefined' && 'setSinkId' in HTMLMediaElement.prototype
    };
    const devices = () => window.ipopCallDevices || NO_DEVICES;
    // Camera for 1:1 calls lives in webrtc-video.js; without it the call is audio only, as before.
    const NO_VIDEO = { onPeer() { }, onRemoteOffer() { }, onNegotiated() { }, onTrack() { }, onEnd() { } };
    const video = () => window.ipopCallVideo || NO_VIDEO;
    const pipe = {
        input: async id => (await switchInput(id)).ok,
        output: id => switchOutput(id),
        inputDead: () => { const t = localStream && localStream.getAudioTracks()[0]; return !!t && t.readyState === 'ended'; }
    };

    const analysers = { local: null, remote: null, test: null };
    // The MediaStreamSource feeding each analyser: disconnected when replaced (device switch,
    // a renegotiated remote track) so old graphs don't pile up in the AudioContext.
    const meterSources = { local: null, remote: null, test: null };
    let meterFrame = null;
    let testStream = null;

    const defaultIceServers = [{ urls: ['stun:stun.l.google.com:19302'] }];
    let rtcConfig = { iceServers: defaultIceServers };

    const CONNECT_TIMEOUT_MS = 20000;
    // A dropped network: either side restarts ICE, a few times, before calling it lost.
    const MAX_ICE_RESTARTS = 4;
    const DISCONNECT_RESTART_MS = 4000;

    function notify(method, ...args) {
        if (!dotNetRef) return;
        try { dotNetRef.invokeMethodAsync(method, ...args).catch(() => { }); } catch (e) { }
    }

    function reportError(message) {
        console.warn('[IPop Calls]', message);
        notify('OnWebRtcError', message);
    }

    function reportState(state) {
        notify('OnConnectionStateChanged', state);
    }

    function getAudioContext() {
        if (!audioCtx || audioCtx.state === 'closed') {
            audioCtx = new (window.AudioContext || window.webkitAudioContext)();
        }
        if (audioCtx.state === 'suspended') {
            audioCtx.resume().catch(() => { });
        }
        return audioCtx;
    }

    // ── Environment checks ───────────────────────────────────────────────────

    /// What the browser allows here. The microphone is only exposed on https or localhost.
    function checkSupport() {
        return {
            secure: !!window.isSecureContext,
            mediaDevices: !!(navigator.mediaDevices && navigator.mediaDevices.getUserMedia),
            webRtc: typeof RTCPeerConnection !== 'undefined',
            outputSelect: typeof HTMLMediaElement !== 'undefined' && 'setSinkId' in HTMLMediaElement.prototype,
            video: video().enabled ? !!video().enabled() : false,   // 1:1 video switched on in this browser (webrtc-video.js flag)
            share: window.ipopCallShare ? window.ipopCallShare.support() : 'no'   // 'yes' | 'native' (Android app) | 'no'
        };
    }

    function micErrorMessage(err) {
        window.ipopClientError?.audio?.('mic', err && err.name);
        switch (err && err.name) {
            case 'NotAllowedError':
            case 'SecurityError':
                return { code: 'denied', message: 'Microphone permission was denied. Click the lock icon in the address bar, allow Microphone, then try again.' };
            case 'NotFoundError':
            case 'DevicesNotFoundError':
            case 'OverconstrainedError':
                return { code: 'no-device', message: 'No microphone detected. Plug in a headset or mic, or continue in listen-only mode.' };
            case 'NotReadableError':
            case 'TrackStartError':
                return { code: 'busy', message: 'The microphone is being used by another app (Zoom/Teams?). Close that app, then try again.' };
            default:
                return { code: 'error', message: 'Couldn\'t open the microphone: ' + ((err && err.message) || 'unknown error') };
        }
    }

    const insecureMessage = 'Calls need HTTPS: browsers only allow the microphone on https or localhost pages.';

    // strict: a device the user picked must not silently become the default one.
    async function openMic(deviceId, strict) {
        const base = { echoCancellation: true, noiseSuppression: true, autoGainControl: true };
        const audio = deviceId ? { ...base, deviceId: { exact: deviceId } } : base;
        try {
            return await navigator.mediaDevices.getUserMedia({ audio, video: false });
        } catch (e) {
            // A remembered device may have been unplugged — fall back to the default one.
            if (!strict && deviceId && (e.name === 'OverconstrainedError' || e.name === 'NotFoundError')) {
                return await navigator.mediaDevices.getUserMedia({ audio: base, video: false });
            }
            throw e;
        }
    }

    /// Pre-call check: asks for the microphone before we ring anyone, so a denied
    /// permission is reported to the caller instead of producing a silent call.
    async function prepareMic(deviceId) {
        // null = a call is being placed: it starts on the system default devices.
        if (deviceId === null) devices().reset();
        const support = checkSupport();
        if (!support.mediaDevices) {
            return { ok: false, code: support.secure ? 'unsupported' : 'insecure', message: support.secure ? 'This browser doesn\'t support the microphone.' : insecureMessage };
        }
        if (localStream && localStream.getAudioTracks().some(t => t.readyState === 'live')) {
            devices().attach(pipe);
            return { ok: true };
        }
        try {
            const gen = generation;
            const stream = await openMic(devices().selected().input);
            if (gen !== generation) {
                // endCall ran while the prompt was open (hung up, or the call ended): release it.
                stream.getTracks().forEach(t => t.stop());
                return { ok: false, code: 'ended', message: 'The call ended.' };
            }
            localStream = stream;
            devices().attach(pipe);
            return { ok: true };
        } catch (e) {
            const err = micErrorMessage(e);
            return { ok: false, code: err.code, message: err.message };
        }
    }

    // ── Tones ────────────────────────────────────────────────────────────────

    function stopAudioTones() {
        if (window.ipopSound) window.ipopSound.stopLoop();
    }

    // Call tones are the files in wwwroot/sounds (js/sounds.js), so they match the notification set
    // and follow the user's volume.
    function playRingtone() {
        stopAudioTones();
        if (window.ipopSound) window.ipopSound.loop('ringtone');
    }

    /// Outgoing ringback (sounds/ringback.mp3).
    function playDialTone() {
        stopAudioTones();
        if (window.ipopSound) window.ipopSound.loop('ringback');
    }

    function playEndTone() {
        stopAudioTones();
        if (window.ipopSound) window.ipopSound.play('hangup');
    }

    // ── Level meters ─────────────────────────────────────────────────────────

    function detachMeter(type) {
        if (meterSources[type]) { try { meterSources[type].disconnect(); } catch { } }
        meterSources[type] = null;
        analysers[type] = null;
    }

    function attachMeter(stream, type) {
        try {
            detachMeter(type);
            const ctx = getAudioContext();
            const source = ctx.createMediaStreamSource(stream);
            const analyser = ctx.createAnalyser();
            analyser.fftSize = 256;
            source.connect(analyser);
            meterSources[type] = source;
            analysers[type] = analyser;
            if (!meterFrame) meterFrame = requestAnimationFrame(tickMeters);
        } catch (e) {
            console.warn('Meter setup error:', e);
        }
    }

    const levelBuffer = new Uint8Array(256);
    function levelOf(analyser) {
        analyser.getByteTimeDomainData(levelBuffer);
        let sum = 0;
        for (let i = 0; i < levelBuffer.length; i++) {
            const v = (levelBuffer[i] - 128) / 128;
            sum += v * v;
        }
        // RMS → a perceptual-ish 0..1 (speech sits around 0.02–0.2 RMS).
        return Math.min(1, Math.sqrt(sum / levelBuffer.length) * 4);
    }

    const levels = { local: 0, remote: 0, test: 0 };
    function tickMeters() {
        meterFrame = null;
        let any = false;
        for (const type of ['local', 'remote', 'test']) {
            const analyser = analysers[type];
            if (!analyser) continue;
            any = true;
            let level = levelOf(analyser);
            if (type === 'local' && localStream && !localStream.getAudioTracks().some(t => t.enabled)) level = 0;
            // Fast attack, slow release so the bar does not flicker.
            levels[type] = level > levels[type] ? level : levels[type] * 0.85 + level * 0.15;
            document.querySelectorAll(`[data-meter="${type}"]`).forEach(el => el.style.setProperty('--level', levels[type].toFixed(3)));
            if (type !== 'test') {
                document.querySelectorAll(`.avatar-${type}-speaker`).forEach(el => el.classList.toggle('speaking', levels[type] > 0.12));
            }
        }
        if (any) meterFrame = requestAnimationFrame(tickMeters);
    }

    function getLevels() {
        return { local: levels.local, remote: levels.remote, test: levels.test };
    }

    // ── Devices ──────────────────────────────────────────────────────────────
    // The picker and the headset hot-swap go through window.ipopCallDevices, which calls these two
    // through `pipe`. They report failure (never throw) and leave the choice untouched when they fail.

    /// Switch microphone mid-call without renegotiating (replaceTrack on the audio sender).
    async function switchInput(deviceId) {
        if (!localStream && !peerConnection) return { ok: true };
        try {
            const fresh = await openMic(deviceId || null, true);
            const track = fresh.getAudioTracks()[0];
            const wasMuted = localStream ? !localStream.getAudioTracks().some(t => t.enabled) : false;
            track.enabled = !wasMuted;
            if (peerConnection) {
                const sender = peerConnection.getSenders().find(s => s.track && s.track.kind === 'audio')
                    || peerConnection.getTransceivers().map(t => t.sender).find(s => !s.track);
                if (sender) await sender.replaceTrack(track);
            }
            if (localStream) localStream.getTracks().forEach(t => t.stop());
            localStream = fresh;
            attachMeter(localStream, 'local');
            return { ok: true };
        } catch (e) {
            const err = micErrorMessage(e);
            console.warn('[IPop Calls] microphone switch failed:', err.message);
            return { ok: false, code: err.code, message: err.message };
        }
    }

    async function switchOutput(deviceId) {
        if (!devices().outputSupported()) return false;
        if (!remoteAudioEl) return true;   // applied when the other side's audio arrives (ensureRemoteAudio)
        try { await remoteAudioEl.setSinkId(deviceId || ''); return true; }
        catch (e) { console.warn('[IPop Calls] speaker switch failed:', e && e.message); return false; }
    }

    // ── Device test (no call needed) ─────────────────────────────────────────

    async function startMicTest(deviceId) {
        stopMicTest();
        const support = checkSupport();
        if (!support.mediaDevices) {
            return { ok: false, code: support.secure ? 'unsupported' : 'insecure', message: support.secure ? 'This browser doesn\'t support the microphone.' : insecureMessage };
        }
        try {
            testStream = await openMic(deviceId || null);
            attachMeter(testStream, 'test');
            const label = testStream.getAudioTracks()[0]?.label || '';
            return { ok: true, label };
        } catch (e) {
            const err = micErrorMessage(e), why = await window.ipopMeetingAudio?.micProblem(e);   // why: MeetingAudioAlert.Text
            return { ok: false, code: err.code, message: err.message, why };
        }
    }

    function stopMicTest() {
        if (testStream) testStream.getTracks().forEach(t => t.stop());
        testStream = null;
        detachMeter('test');
        levels.test = 0;
        document.querySelectorAll('[data-meter="test"]').forEach(el => el.style.setProperty('--level', '0'));
    }

    /// Plays a short chime on the chosen speaker (setSinkId where supported).
    async function playTestTone(deviceId) {
        const ctx = new (window.AudioContext || window.webkitAudioContext)();
        const dest = ctx.createMediaStreamDestination();
        const gain = ctx.createGain();
        gain.connect(dest);
        [523.25, 659.25, 783.99].forEach((f, i) => {
            const osc = ctx.createOscillator();
            osc.frequency.value = f;
            osc.connect(gain);
            osc.start(ctx.currentTime + i * 0.18);
            osc.stop(ctx.currentTime + i * 0.18 + 0.22);
        });
        gain.gain.setValueAtTime(0.15, ctx.currentTime);
        const el = new Audio();
        el.srcObject = dest.stream;
        try {
            if (deviceId && el.setSinkId) await el.setSinkId(deviceId);
            await el.play();
        } catch (e) {
            ctx.close();
            return { ok: false, message: 'The speaker couldn\'t play sound: ' + e.message };
        }
        setTimeout(() => { el.pause(); el.srcObject = null; ctx.close(); }, 900);
        return { ok: true };
    }

    // ── WebRTC ───────────────────────────────────────────────────────────────

    let initPromise = null;
    let candidateQueue = [];
    // Bumped by endCall: a microphone prompt still open when the call ends must not leave the
    // mic on, and an initCall waiting on it must not build a peer connection for a call that is over.
    let generation = 0;

    /// ICE servers from /api/calls/config (STUN + the LAN TURN). Kept for later inits.
    function configure(iceServers) {
        if (Array.isArray(iceServers) && iceServers.length > 0) {
            rtcConfig = { iceServers };
        }
    }

    let autoplayRetryArmed = false;

    function ensureRemoteAudio(stream) {
        if (!remoteAudioEl) {
            remoteAudioEl = document.getElementById('ipop-remote-audio');
            if (!remoteAudioEl) {
                remoteAudioEl = document.createElement('audio');
                remoteAudioEl.id = 'ipop-remote-audio';
                remoteAudioEl.autoplay = true;
                remoteAudioEl.playsInline = true;
                // Off-screen rather than display:none so browsers never pause or throttle playback.
                Object.assign(remoteAudioEl.style, { position: 'fixed', left: '-9999px', top: '-9999px', width: '1px', height: '1px', opacity: '0' });
                document.body.appendChild(remoteAudioEl);
            }
        }
        remoteAudioEl.srcObject = stream;
        remoteAudioEl.volume = 1.0;
        remoteAudioEl.muted = false;
        // Always set it: the element outlives the call, so without this the speaker of the last call sticks.
        if (remoteAudioEl.setSinkId) remoteAudioEl.setSinkId(devices().selected().output || '').catch(() => { });

        const playPromise = remoteAudioEl.play();
        if (playPromise !== undefined) {
            playPromise.catch(() => {
                window.ipopClientError?.audio?.('call-play', 'NotAllowedError');
                reportError('The browser blocked the other person\'s audio. Click anywhere on the page to turn on audio.');
                if (autoplayRetryArmed) return;   // one pending retry, however often play() is refused
                autoplayRetryArmed = true;
                document.addEventListener('click', () => {
                    autoplayRetryArmed = false;
                    if (remoteAudioEl && remoteAudioEl.srcObject) remoteAudioEl.play().then(() => notify('OnWebRtcError', '')).catch(() => { });
                }, { once: true });
            });
        }
    }

    async function drainCandidateQueue() {
        if (!peerConnection || !peerConnection.remoteDescription) return;
        while (candidateQueue.length > 0) {
            const cand = candidateQueue.shift();
            try { await peerConnection.addIceCandidate(new RTCIceCandidate(cand)); }
            catch (err) { console.warn('[IPop WebRTC] Failed to add queued candidate:', err); }
        }
    }

    function clearConnectTimer() {
        if (connectTimer) { clearTimeout(connectTimer); connectTimer = null; }
    }

    function armConnectTimer() {
        clearConnectTimer();
        connectTimer = setTimeout(() => {
            if (!peerConnection || peerConnection.connectionState === 'connected') return;
            reportState('failed');
            reportError('Audio couldn\'t connect within 20 seconds. A network or firewall may be blocking it; try calling again.');
        }, CONNECT_TIMEOUT_MS);
    }

    // Every offer carries an id ("n") and its answer says which offer it answers ("re"). An answer to an older offer (a
    // resent copy answered twice, an offer of a connection that is gone) is dropped quietly instead of hitting the newer
    // offer ("The order of m-lines in answer doesn't match"). Older clients ignore both fields; their answers must at least
    // have our offer's m-line count.
    let offerId = null;
    const mLines = sdp => ((sdp || '').match(/^m=/gm) || []).length;
    const offerJson = d => JSON.stringify({ type: d.type, sdp: d.sdp, n: offerId });
    function staleAnswer(desc) {
        const mine = peerConnection.localDescription;
        return desc.re ? desc.re !== offerId : mLines(desc.sdp) !== mLines(mine && mine.sdp);
    }

    async function sendOffer(options) {
        const offer = await peerConnection.createOffer(options);
        await peerConnection.setLocalDescription(offer);
        offerId = Math.random().toString(36).slice(2, 10);
        notify('OnOfferGenerated', currentCallId, offerJson(offer));
    }

    /// Both sides came back at once and the other side may have missed our offer (it was still loading): the same offer
    /// again on the same connection. An answer to either copy fits; a copy that arrives twice is just answered twice.
    async function resendOffer(callId) {
        if (initPromise) await initPromise;
        if (!peerConnection || currentCallId !== callId || peerConnection.signalingState !== 'have-local-offer') return false;
        notify('OnOfferGenerated', callId, offerJson(peerConnection.localDescription));
        return true;
    }

    /// webrtc-video.js added its video slots (the answerer can do video): one more offer on the same connection.
    function offerVideo(pc) {
        if (pc !== peerConnection || pc.signalingState !== 'stable') return false;
        sendOffer().catch(e => console.warn('[IPop WebRTC] video offer failed:', e));
        return true;
    }

    function clearRestartTimer() {
        if (restartTimer) { clearTimeout(restartTimer); restartTimer = null; }
    }

    /// New ICE credentials over the same peer connection: recovers a changed network (Wi-Fi to
    /// LAN, VPN, sleep). Either side may start it; the other answers like any offer.
    function restartIce() {
        if (!peerConnection || restartAttempts >= MAX_ICE_RESTARTS) return false;
        if (peerConnection.signalingState !== 'stable') return true; // an offer is already in flight
        restartAttempts++;
        reportState('reconnecting');
        try { if (peerConnection.restartIce) peerConnection.restartIce(); } catch { }
        sendOffer({ iceRestart: true }).catch(e => console.warn('[IPop WebRTC] ICE restart offer failed:', e));
        armConnectTimer();
        return true;
    }

    function onConnectionState() {
        if (!peerConnection) return;
        const s = peerConnection.connectionState;
        if (s === 'connected') {
            clearConnectTimer();
            clearRestartTimer();
            restartAttempts = 0;
            reportState('connected');
        } else if (s === 'connecting' || s === 'new') {
            reportState('connecting');
        } else if (s === 'disconnected') {
            // Usually a blip that ICE recovers from on its own; if it doesn't within a few
            // seconds, restart ICE instead of waiting for "failed".
            reportState('reconnecting');
            clearRestartTimer();
            restartTimer = setTimeout(() => {
                restartTimer = null;
                if (peerConnection && peerConnection.connectionState === 'disconnected') restartIce();
            }, DISCONNECT_RESTART_MS + (isCallerSide ? 0 : 1500)); // caller first: avoids two offers crossing
            armConnectTimer();
        } else if (s === 'failed') {
            clearRestartTimer();
            if (!restartIce()) {
                clearConnectTimer();
                reportState('failed');
                reportError('The audio connection dropped. Try calling again.');
            }
        }
    }

    /// The other side reloaded or reconnected and will send a fresh offer: drop our dead
    /// peer connection (keep the mic) and answer as a new one.
    async function resetPeer(callId) {
        if (currentCallId && currentCallId !== callId) return;
        clearConnectTimer();
        clearRestartTimer();
        candidateQueue = [];
        if (peerConnection) { try { peerConnection.close(); } catch { } peerConnection = null; }
        await initCall(callId, false, dotNetRef);
        reportState('reconnecting');
    }

    async function initCall(callId, isCaller, helper, iceServers) {
        dotNetRef = helper || dotNetRef;
        configure(iceServers);
        stopAudioTones();

        // Already set up for this call (e.g. an early offer started the callee side).
        if (peerConnection && currentCallId === callId) return { success: true };
        if (initPromise) return initPromise;

        if (currentCallId !== callId) candidateQueue = [];
        currentCallId = callId;
        isCallerSide = !!isCaller;
        restartAttempts = 0;

        if (typeof RTCPeerConnection === 'undefined') {
            const err = 'This browser doesn\'t support voice calls (WebRTC).';
            reportError(err);
            reportState('failed');
            return { success: false, error: err };
        }

        const gen = generation;
        initPromise = (async () => {
            try {
                reportState('connecting');
                const ctx = getAudioContext();
                if (ctx && ctx.state === 'suspended') await ctx.resume().catch(() => { });

                const mic = await prepareMic();
                if (gen !== generation) return { success: false, error: 'ended' };   // hung up meanwhile
                devices().attach(pipe);   // listen-only calls too: the speaker can still change
                if (!mic.ok) {
                    // Keep the call alive in listen-only mode; tell the user why they can't be heard.
                    reportError(mic.message + ' (You can still listen.)');
                }
                if (localStream) {
                    localStream.getAudioTracks().forEach(track => { track.enabled = true; });
                    attachMeter(localStream, 'local');
                }

                if (peerConnection) { peerConnection.close(); peerConnection = null; }
                peerConnection = new RTCPeerConnection(rtcConfig);
                offerId = null;

                if (localStream) {
                    localStream.getAudioTracks().forEach(track => peerConnection.addTrack(track, localStream));
                } else if (isCaller) {
                    peerConnection.addTransceiver('audio', { direction: 'recvonly' });
                }

                video().onPeer(peerConnection, callId, isCaller, notify, offerVideo);
                peerConnection.ontrack = (event) => {
                    if (event.track && event.track.kind === 'video') { video().onTrack(event, peerConnection); return; }
                    const stream = (event.streams && event.streams[0]) ? event.streams[0] : new MediaStream([event.track]);
                    ensureRemoteAudio(stream);
                    attachMeter(stream, 'remote');
                };
                peerConnection.onicecandidate = (event) => {
                    if (event.candidate && currentCallId) {
                        notify('OnIceCandidateGenerated', currentCallId, JSON.stringify(event.candidate));
                    }
                };
                peerConnection.onconnectionstatechange = onConnectionState;

                armConnectTimer();
                startStats();
                if (isCaller) await sendOffer({ offerToReceiveAudio: true });   // video: the transceivers onPeer added
                return { success: true };
            } catch (err) {
                const msg = err.message || 'Couldn\'t start audio.';
                reportError(msg);
                reportState('failed');
                return { success: false, error: msg };
            }
        })();

        const mine = initPromise;
        try {
            return await mine;
        } finally {
            if (initPromise === mine) initPromise = null;
        }
    }

    /// polite (offers only): .NET's tie-break when two offers cross (CallState.Glare.cs). false = keep ours and drop theirs
    /// (the other side answers ours); true or null (no tab id) = drop ours and answer theirs.
    async function handleSignal(callId, type, payload, polite) {
        try {
            // Only SDP and ICE here: any other signal (a newer client's "media") must never start a peer connection.
            if (type !== 'offer' && type !== 'answer' && type !== 'candidate') return;
            if (!peerConnection && !initPromise) {
                if (type === 'candidate') {
                    candidateQueue.push(JSON.parse(payload));
                    return;
                }
                // The offer can beat our own "active" state update — set up the callee side now.
                await initCall(callId, false, dotNetRef);
            }
            if (initPromise) await initPromise;
            if (!peerConnection || callId !== currentCallId) return;

            if (type === 'offer') {
                // Both sides offered at once (both came back from a reload, two ICE restarts). Only one side may roll back:
                // when both did, each dropped the other's answer and the call hung on "Connecting audio…".
                if (peerConnection.signalingState === 'have-local-offer') {
                    if (polite === false) return;
                    if (peerConnection.currentRemoteDescription) {
                        try { await peerConnection.setLocalDescription({ type: 'rollback' }); } catch { }
                    } else {
                        // Our offer was this connection's first: answer theirs on a fresh connection, as the callee (video
                        // then waits for our "cap"). Chromium gathered no ICE candidates for an answer after rolling back
                        // a first offer, so a rolled-back connection never connected. Their queued candidates stay (same call).
                        try { peerConnection.close(); } catch { }
                        peerConnection = null;
                        await initCall(callId, false, dotNetRef);
                        if (!peerConnection || callId !== currentCallId) return;
                    }
                }
                const desc = JSON.parse(payload);
                await peerConnection.setRemoteDescription(new RTCSessionDescription({ type: desc.type, sdp: desc.sdp }));
                await drainCandidateQueue();
                await video().onRemoteOffer(peerConnection);
                const answer = await peerConnection.createAnswer();
                await peerConnection.setLocalDescription(answer);
                notify('OnAnswerGenerated', callId, JSON.stringify(desc.n ? { type: answer.type, sdp: answer.sdp, re: desc.n } : answer));
                video().onNegotiated(peerConnection);
            } else if (type === 'answer') {
                // Only an answer to our own pending offer applies; a late or duplicate
                // answer (already "stable") is harmless and must not surface as an error.
                if (peerConnection.signalingState !== 'have-local-offer') return;
                const desc = JSON.parse(payload);
                if (staleAnswer(desc)) { console.debug('[IPop WebRTC] answer to an older offer dropped'); return; }
                await peerConnection.setRemoteDescription(new RTCSessionDescription({ type: desc.type, sdp: desc.sdp }));
                await drainCandidateQueue();
                video().onNegotiated(peerConnection);
            } else if (type === 'candidate') {
                const candidate = JSON.parse(payload);
                if (peerConnection.remoteDescription && peerConnection.remoteDescription.type) {
                    await peerConnection.addIceCandidate(new RTCIceCandidate(candidate));
                } else {
                    candidateQueue.push(candidate);
                }
            }
        } catch (err) {
            console.error('[IPop WebRTC] Error handling signal:', type, err);
            // A late answer or candidate of a connection that moved on is not the person's problem: the connect timer
            // still says so if the call really does not connect. A broken offer stays visible.
            if (type === 'offer') reportError(`Couldn't process the call signal (${type}): ${err.message}`);
        }
    }

    function setMute(isMuted) {
        if (localStream) localStream.getAudioTracks().forEach(track => { track.enabled = !isMuted; });
    }

    /// keep = true while the same call carries on (media rebuilt, call upgraded to a group call).
    function endCall(keep) {
        generation++;
        stopAudioTones();
        clearConnectTimer();
        clearRestartTimer();
        stopStats();
        restartAttempts = 0;
        candidateQueue = [];
        initPromise = null;
        if (localStream) { localStream.getTracks().forEach(track => track.stop()); localStream = null; }
        if (peerConnection) { peerConnection.close(); peerConnection = null; }
        if (remoteAudioEl) { remoteAudioEl.srcObject = null; remoteAudioEl.pause(); }
        detachMeter('local');
        detachMeter('remote');
        levels.local = 0;
        levels.remote = 0;
        document.querySelectorAll('.avatar-local-speaker, .avatar-remote-speaker').forEach(el => el.classList.remove('speaking'));
        currentCallId = null;
        video().onEnd(!!keep);
        devices().detach(pipe, !!keep);
    }

    // ── Link quality (getStats every 5 s) ────────────────────────────────────
    // Packet loss, jitter and round trip of the received audio give "good" | "fair" | "poor",
    // reported only on change (OnQualityChanged): the in-call "weak connection" hint + history.
    let statsTimer = null;
    let lastStats = null;
    let lastQuality = null;

    function startStats() {
        stopStats();
        statsTimer = setInterval(sampleStats, 5000);
    }

    function stopStats() {
        if (statsTimer) { clearInterval(statsTimer); statsTimer = null; }
        lastStats = null;
        lastQuality = null;
    }

    async function sampleStats() {
        if (!peerConnection || peerConnection.connectionState !== 'connected') return;
        try {
            const report = await peerConnection.getStats();
            let inbound = null, rtt = null;
            report.forEach(s => {
                if (s.type === 'inbound-rtp' && s.kind === 'audio') inbound = s;
                if (s.type === 'candidate-pair' && s.state === 'succeeded' && s.nominated && typeof s.currentRoundTripTime === 'number') rtt = s.currentRoundTripTime;
            });
            if (!inbound) return;
            const prev = lastStats;
            lastStats = { lost: inbound.packetsLost || 0, recv: inbound.packetsReceived || 0 };
            if (!prev) return;
            const lost = Math.max(0, lastStats.lost - prev.lost);
            const recv = Math.max(0, lastStats.recv - prev.recv);
            const q = classifyQuality(lost + recv > 0 ? lost / (lost + recv) : 0, inbound.jitter || 0, rtt);
            if (q !== lastQuality) { lastQuality = q; notify('OnQualityChanged', q); }
        } catch { }
    }

    /// Roughly where a voice call stops sounding fine (Opus hides a little loss).
    function classifyQuality(loss, jitter, rtt) {
        if (loss > 0.08 || jitter > 0.1 || (rtt !== null && rtt > 0.6)) return 'poor';
        if (loss > 0.03 || jitter > 0.04 || (rtt !== null && rtt > 0.3)) return 'fair';
        return 'good';
    }

    /// "Reconnect audio" after a failure: fresh ICE over the same peer connection, attempts reset.
    function reconnect() {
        if (!peerConnection) return false;
        restartAttempts = 0;
        if (peerConnection.signalingState === 'have-local-offer') {
            peerConnection.setLocalDescription({ type: 'rollback' }).catch(() => { });
        }
        return restartIce();
    }

    /// The hub dropped and came back: is the media itself still fine? Then nothing needs renegotiating.
    function isHealthy(callId) {
        return !!peerConnection && currentCallId === callId
            && (peerConnection.connectionState === 'connected' || peerConnection.connectionState === 'connecting');
    }

    window.ipopAudio = {
        reconnect,
        isHealthy,
        classifyQuality,
        checkSupport,
        prepareMic,
        configure,
        playRingtone,
        playDialTone,
        playEndTone,
        stopAudioTones,
        initCall,
        handleSignal,
        resetPeer,
        resendOffer,
        setMute,
        endCall,
        getLevels,
        startMicTest,
        stopMicTest,
        playTestTone
    };
})();
