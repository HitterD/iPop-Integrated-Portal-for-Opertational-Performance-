/* Static Egress page: deliberately independent of Blazor and application authentication. */
(function (root) {
    'use strict';
    function displayName(person) { return person.name?.trim() || 'Participant'; }
    function initials(name) {
        return name.trim().split(/\s+/u).filter(Boolean).slice(0, 2).map(word => Array.from(word)[0]).join('').toUpperCase() || '?';
    }
    function calculateLayout(participants) {
        const people = participants.filter(p => !p.identity.startsWith('EG_'));
        const share = people.find(p => p.sharing) || null;
        const tiles = people.slice(0, share ? 5 : 20);
        const columns = share ? 1 : Math.min(5, Math.max(1, Math.ceil(Math.sqrt(tiles.length))));
        return { mode: share ? 'share' : 'grid', share, tiles, columns, rows: Math.max(1, Math.ceil(tiles.length / columns)) };
    }
    // The recorder (Egress' Chrome) runs in UTC, so never format through Date in its timezone: print the wall-clock
    // time written in the ISO value itself (the API sends the server's local time with its offset).
    const months = ['Jan', 'Feb', 'Mar', 'Apr', 'May', 'Jun', 'Jul', 'Aug', 'Sep', 'Oct', 'Nov', 'Dec'];
    function badgeDate(value) {
        const m = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})/.exec(value || '');
        if (!m || +m[2] < 1 || +m[2] > 12) return '';
        return `${+m[3]} ${months[+m[2] - 1]} ${m[1]}, ${m[4]}:${m[5]}`;
    }
    // The rooms' two colours (css/v6/meeting-kit.css) and drawings (img/rooms.svg). An unknown name keeps the plain swatch.
    const rooms = {
        'robusta': ['#9a6849', '#3d251a'],
        'arabika': ['#e2a965', '#8e5228'],
        'kalosi': ['#86bf8b', '#255a3e'],
        'kapal-api': ['#f37758', '#9c2318'],
        'toraja': ['#8b98ea', '#2b3683'],
        'gayo': ['#54b9ae', '#105a57'],
        'mandailing': ['#c180b8', '#632460'],
        'kintamani': ['#63aedd', '#165580'],
        'flores': ['#ea8aa3', '#922c50'],
        'liberika': ['#b5ae54', '#525317'],
    };
    function roomArt(name) {
        const key = (name || '').trim().toLowerCase().replace(/\s+/g, '-');
        return Object.hasOwn(rooms, key) ? { key, a: rooms[key][0], b: rooms[key][1] } : null;
    }
    const api = { roomArt, calculateLayout, displayName, initials, badgeDate };
    if (typeof module === 'object' && module.exports) module.exports = api;
    if (!root.document) return;

    const document = root.document;
    const query = new URLSearchParams(root.location.search);
    const roomName = query.get('room') || 'Meeting room';
    document.getElementById('room-name').textContent = roomName;
    document.getElementById('meeting-title').textContent = query.get('title') || 'Meeting';
    document.getElementById('meeting-date').textContent = badgeDate(query.get('date'));
    const art = roomArt(roomName);
    if (art) {
        const swatch = document.getElementById('swatch');
        swatch.style.setProperty('--a', art.a);
        swatch.style.setProperty('--b', art.b);
        document.getElementById('room-art').setAttribute('href', `../img/rooms.svg#${art.key}`);
    }

    const LK = root.LivekitClient;
    const stage = document.getElementById('stage');
    const audioHost = document.getElementById('audio');
    const tiles = new Map();
    const audio = new Map();
    // TrackUnsubscribed can precede the SDK clearing publication.track.
    const unsubscribed = new WeakSet();
    let started = false, ended = false, connected = false, fallback;
    function participants() {
        return [...room.remoteParticipants.values()].filter(p => !p.identity.startsWith('EG_'));
    }
    function startSignal(allowEmpty = false) {
        if (!connected || started || ended) return;
        const people = participants();
        if (!people.length && !allowEmpty) return;
        if (people.length) {
            const expectedVideo = people.some(p => publication(p, LK.Track.Source.Camera) || publication(p, LK.Track.Source.ScreenShare));
            const visible = [...tiles.values()];
            if (visible.some(item => item.expectedVideo && !item.ready)) return;
            if (expectedVideo && !visible.some(item => item.ready)) return;
        }
        started = true;
        clearTimeout(fallback);
        console.log('START_RECORDING');
    }
    function endSignal() {
        if (ended) return;
        ended = true;
        clearTimeout(fallback);
        for (const item of [...tiles.values(), ...audio.values()]) detach(item);
        tiles.clear(); audio.clear();
        console.log('END_RECORDING');
    }
    function detach(item) {
        if (item.track && item.media) item.track.detach(item.media);
        item.element.remove();
    }
    function play(media) { const result = media.play(); if (result?.catch) result.catch(() => {}); }
    function publication(participant, source) {
        // A published, unmuted video is expected even while subscription is pending.
        return [...participant.trackPublications.values()].find(p => p.source === source && !p.isMuted);
    }
    function makeTile(person, track, sharing) {
        const element = document.createElement('section');
        element.className = 'tile' + (sharing ? ' share-main' : '');
        const mono = document.createElement('span'); mono.className = 'initials';
        const name = document.createElement('span'); name.className = 'name';
        element.append(mono, name);
        let media;
        const item = { element, mono, name, track, ready: false };
        if (track) {
            media = document.createElement('video'); media.autoplay = true; media.muted = true; media.playsInline = true;
            element.append(media); track.attach(media); play(media);
            // Start only after decoded media reaches the compositor, not on TrackSubscribed alone.
            const ready = () => {
                if (unsubscribed.has(track) || ![...tiles.values()].includes(item)) return;
                item.ready = true;
                root.requestAnimationFrame(() => startSignal());
            };
            if (media.requestVideoFrameCallback) media.requestVideoFrameCallback(ready);
            else media.addEventListener('loadeddata', ready, { once: true });
        }
        item.media = media;
        return item;
    }
    if (!LK || !query.get('url') || !query.get('token')) {
        const message = document.createElement('p'); message.className = 'empty'; message.textContent = 'Waiting for meeting connection'; stage.append(message);
        return;
    }
    // SDK debug/error context may include signaling URLs; only our credential-free markers are logged.
    LK.setLogLevel('silent');
    const room = new LK.Room({ adaptiveStream: false, dynacast: false });
    function render() {
        if (ended) return;
        const people = participants().map(p => ({
            identity: p.identity, name: p.name, participant: p,
            sharing: !!publication(p, LK.Track.Source.ScreenShare),
        }));
        const layout = calculateLayout(people);
        stage.className = layout.mode;
        stage.style.setProperty('--columns', layout.columns);
        stage.style.setProperty('--rows', layout.rows);
        const wanted = new Set();
        function tile(person, sharing) {
            const key = (sharing ? 'share:' : 'camera:') + person.identity;
            wanted.add(key);
            const pub = publication(person.participant, sharing ? LK.Track.Source.ScreenShare : LK.Track.Source.Camera);
            const track = pub?.track && !unsubscribed.has(pub.track) ? pub.track : undefined;
            let item = tiles.get(key);
            if (!item || item.track !== track) {
                if (item) detach(item);
                item = makeTile(person, track, sharing); tiles.set(key, item);
            }
            item.expectedVideo = !!pub;
            item.mono.textContent = initials(displayName(person));
            item.name.textContent = displayName(person) + (sharing ? ' · sharing' : '');
            item.element.classList.toggle('speaking', person.participant.isSpeaking);
            return item.element;
        }
        const children = [];
        if (layout.share) {
            children.push(tile(layout.share, true));
            const strip = document.createElement('div'); strip.className = 'strip';
            strip.style.setProperty('--rows', layout.rows);
            for (const person of layout.tiles) strip.append(tile(person, false));
            children.push(strip);
        } else for (const person of layout.tiles) children.push(tile(person, false));
        if (!people.length) {
            const message = document.createElement('p'); message.className = 'empty'; message.textContent = 'Waiting for participants'; children.push(message);
        }
        stage.replaceChildren(...children);
        for (const [key, item] of tiles) if (!wanted.has(key)) { detach(item); tiles.delete(key); }
        // Audio is independent of visible tiles: record everyone, including screen-share audio.
        const wantedAudio = new Set();
        for (const person of people) for (const pub of person.participant.trackPublications.values()) {
            if (!pub.track || unsubscribed.has(pub.track) || pub.kind !== LK.Track.Kind.Audio || pub.isMuted) continue;
            wantedAudio.add(pub.trackSid);
            const current = audio.get(pub.trackSid);
            if (!current || current.track !== pub.track) {
                if (current) detach(current);
                const media = document.createElement('audio'); media.autoplay = true;
                audioHost.append(media); pub.track.attach(media); play(media);
                audio.set(pub.trackSid, { element: media, media, track: pub.track });
            }
        }
        for (const [key, item] of audio) if (!wantedAudio.has(key)) { detach(item); audio.delete(key); }
        // Ready frames may already have arrived while another publication was pending.
        // Re-evaluate after every view update (leave/mute included), using the same guards.
        root.requestAnimationFrame(() => root.requestAnimationFrame(() => startSignal()));
    }
    for (const event of ['ParticipantConnected', 'ParticipantDisconnected', 'TrackMuted', 'TrackUnmuted', 'ParticipantNameChanged', 'ActiveSpeakersChanged'])
        room.on(LK.RoomEvent[event], render);
    room.on(LK.RoomEvent.TrackUnsubscribed, track => {
        unsubscribed.add(track);
        // Reconciliation ignores this object even if the SDK publication still references it.
        render();
    });
    room.on(LK.RoomEvent.TrackSubscribed, track => {
        unsubscribed.delete(track);
        render();
    });
    room.on(LK.RoomEvent.Disconnected, endSignal);
    room.connect(query.get('url'), query.get('token'), { autoSubscribe: true }).then(async () => {
        connected = true;
        // Egress Chromium permits autoplay; startAudio also resumes the SDK audio context.
        try { await room.startAudio(); } catch { /* media elements continue attempting playback */ }
        render();
        fallback = setTimeout(() => {
            // Only an actually empty room may use the timeout; pending media must wait.
            if (!participants().length) root.requestAnimationFrame(() => startSignal(true));
        }, 3000);
    }).catch(() => {
        // No error object/URL logging: SDK errors can contain connection credentials.
        console.error('Recording connection failed'); endSignal();
    });
})(typeof window === 'object' ? window : globalThis);
