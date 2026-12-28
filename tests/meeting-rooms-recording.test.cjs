const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const file = path.join(__dirname, '../src/IPop.Web/wwwroot/recording/recording.js');
const template = fs.existsSync(file) ? require(file) : {};

test('recording template exposes the pure layout calculation', () => {
    assert.equal(typeof template.calculateLayout, 'function');
});
test('share uses main and at most five right-strip tiles, excluding EG_ identities', () => {
    const people = Array.from({ length: 8 }, (_, i) => ({ identity: `user-${i}`, name: `User ${i}`, sharing: i === 6 }));
    people.unshift({ identity: 'EG_recorder', sharing: true });
    const layout = template.calculateLayout(people);
    assert.equal(layout.mode, 'share');
    assert.equal(layout.share.identity, 'user-6');
    assert.equal(layout.tiles.length, 5);
    assert.ok(layout.tiles.every(p => !p.identity.startsWith('EG_')));
    assert.equal(layout.columns, 1);
    assert.equal(layout.rows, 5);
});
test('no share grid contains up to twenty participants with bounded tile math', () => {
    for (let n = 0; n <= 24; n++) {
        const layout = template.calculateLayout(Array.from({ length: n }, (_, i) => ({ identity: `${i}` })));
        assert.equal(layout.mode, 'grid');
        assert.equal(layout.tiles.length, Math.min(n, 20));
        assert.ok(layout.columns * layout.rows >= Math.min(n, 20));
        assert.ok(layout.columns <= 5 && layout.rows <= 4);
    }
});
test('four participants use the approved two by two grid', () => {
    const layout = template.calculateLayout(Array.from({ length: 4 }, (_, i) => ({ identity: `${i}` })));
    assert.equal(layout.columns, 2);
    assert.equal(layout.rows, 2);
});
test('all ten rooms have their colours and a drawing, the same as the app; other names have none', () => {
    const www = path.join(__dirname, '../src/IPop.Web/wwwroot');
    const svg = fs.readFileSync(path.join(www, 'img/rooms.svg'), 'utf8');
    // Browsers draw nothing at all from a sprite that is not well-formed XML; "--" inside a comment is enough.
    for (const [, comment] of svg.matchAll(/<!--([\s\S]*?)-->/g)) assert.ok(!comment.includes('--'), 'XML comment with "--"');
    const css = fs.readFileSync(path.join(www, 'css/v6/meeting-kit.css'), 'utf8');
    const names = ['Robusta', 'Arabika', 'Kalosi', 'Kapal Api', 'Toraja', 'Gayo', 'Mandailing', 'Kintamani', 'Flores', 'Liberika'];
    for (const name of names) {
        const art = template.roomArt(name);
        assert.ok(svg.includes(`<symbol id="${art.key}"`), name);
        assert.ok(css.includes(`.r-${art.key}, .mr-r-${art.key}, .mrt-r-${art.key} { --a:${art.a}; --b:${art.b}; }`), name);
    }
    assert.equal((svg.match(/<symbol /g) || []).length, 10);
    for (const other of ['', null, 'Meeting room', 'constructor']) assert.equal(template.roomArt(other), null);
});
test('initials and fallback names never expose Guid identities', () => {
    assert.equal(template.initials('Sari Andini'), 'SA');
    assert.equal(template.initials('  '), '?');
    assert.equal(template.displayName({ identity: '12345678-1234-1234-1234-123456789abc' }), 'Participant');
});

test('badge date prints the wall-clock time carried in the URL, whatever the recorder timezone', () => {
    // Egress' Chrome runs in UTC; the API sends local time with its offset (QA 2026-10-12: 19:17 WIB showed as 12:17).
    assert.equal(template.badgeDate('2026-10-12T19:17:34+07:00'), '12 Oct 2026, 19:17');
    assert.equal(template.badgeDate('2026-01-05T08:05:00.1234567-03:30'), '5 Jan 2026, 08:05');
    assert.equal(template.badgeDate('not a date'), '');
    assert.equal(template.badgeDate(''), '');
});
function harness(people = []) {
    const logs = [], timers = [], frames = [], rooms = [], attached = [], detached = [], levels = [];
    class Element {
        constructor(tag) { this.tag = tag; this.children = []; this.style = { setProperty() {} }; this.setAttribute = (k, v) => { this[k] = v; }; this.classList = { toggle() {} }; }
        append(...children) { this.children.push(...children); }
        replaceChildren(...children) { this.children = children; }
        remove() { this.removed = true; }
        play() { this.played = true; return Promise.resolve(); }
        requestVideoFrameCallback(fn) { frames.push(fn); }
        set innerHTML(_) { throw Error('Unsafe HTML insertion'); }
    }
    const elements = new Map(['stage', 'audio', 'room-name', 'meeting-title', 'meeting-date', 'swatch', 'room-art'].map(id => [id, new Element(id)]));
    const E = Object.fromEntries(['ParticipantConnected', 'ParticipantDisconnected', 'TrackSubscribed', 'TrackUnsubscribed', 'TrackMuted', 'TrackUnmuted', 'ParticipantNameChanged', 'ActiveSpeakersChanged', 'Disconnected'].map(k => [k, k]));
    const track = kind => ({ kind, attach(el) { attached.push(el); }, detach(el) { detached.push(el); } });
    class Room {
        constructor(options) { this.options = options; this.handlers = {}; this.remoteParticipants = new Map(people.map(p => [p.identity, p])); rooms.push(this); }
        on(e, fn) { this.handlers[e] = fn; return this; }
        connect(url, token, options) { this.connection = { url, token, options }; return Promise.resolve(); }
        startAudio() { return Promise.resolve(); }
    }
    const window = { document: { getElementById: id => elements.get(id), createElement: tag => new Element(tag) },
        location: { search: '?url=ws%3A%2F%2Flivekit%3A7880&token=secret-token&room=Arabika&title=%3Cscript%3Ebad%3C%2Fscript%3E&date=2026-10-12T10%3A14%3A00Z' },
        requestAnimationFrame: fn => fn(), LivekitClient: { Room, RoomEvent: E, Track: { Kind: { Audio: 'audio' }, Source: { Camera: 'camera', ScreenShare: 'screen_share' } }, setLogLevel: level => levels.push(level) } };
    vm.runInNewContext(fs.readFileSync(file, 'utf8'), { window, URLSearchParams, console: { log: x => logs.push(x), error: x => logs.push(x) }, setTimeout: fn => { timers.push(fn); return timers.length; }, clearTimeout() {} });
    return { logs, timers, frames, rooms, elements, attached, detached, levels, track };
}
const settle = async () => { await new Promise(resolve => setImmediate(resolve)); };
for (const source of ['camera', 'screen_share']) {
    test(`published ${source} waits for subscription and a decoded frame, never the empty fallback`, async () => {
        const pub = { source, kind: 'video', trackSid: source, track: undefined };
        const person = { identity: 'user', name: 'User', trackPublications: new Map([[source, pub]]) };
        const h = harness([person]); await settle();
        assert.deepEqual(h.logs, []);
        h.timers.forEach(fn => fn());
        assert.deepEqual(h.logs, []);
        pub.track = h.track('video');
        h.rooms[0].handlers.TrackSubscribed(pub.track, pub, person);
        h.timers.forEach(fn => fn());
        assert.deepEqual(h.logs, []);
        h.frames[0]();
        assert.deepEqual(h.logs, ['START_RECORDING']);
    });
}
for (const change of ['leave', 'mute', 'still-pending']) {
    test(`readiness reconciles ${change} after another participant already decoded its first frame`, async () => {
        const h = harness(); await settle();
        const ready = { identity: 'A', trackPublications: new Map([['camera', { source: 'camera', kind: 'video', track: h.track('video') }]]) };
        const pendingPub = { source: 'camera', kind: 'video', track: undefined };
        const pending = { identity: 'B', trackPublications: new Map([['camera', pendingPub]]) };
        const room = h.rooms[0];
        room.remoteParticipants.set('A', ready); room.remoteParticipants.set('B', pending);
        room.handlers.ParticipantConnected();
        h.frames[0](); // A decoded once; B still blocks this one-shot callback.
        assert.deepEqual(h.logs, []);
        if (change === 'leave') {
            room.remoteParticipants.delete('B'); room.handlers.ParticipantDisconnected(pending);
        } else if (change === 'mute') {
            pendingPub.isMuted = true; room.handlers.TrackMuted(pendingPub, pending);
        } else room.handlers.ActiveSpeakersChanged();
        h.timers.forEach(fn => fn());
        assert.deepEqual(h.logs, change === 'still-pending' ? [] : ['START_RECORDING']);
    });
}
test('empty fallback rechecks participants arriving with pending video', async () => {
    const h = harness(); await settle();
    h.rooms[0].remoteParticipants.set('user', { identity: 'user', trackPublications: new Map([['camera', { source: 'camera', kind: 'video' }]]) });
    h.rooms[0].handlers.ParticipantConnected();
    h.timers.forEach(fn => fn());
    assert.deepEqual(h.logs, []);
});
test('subscribed video with no decoded frame cannot use the three-second fallback', async () => {
    const h = harness(); await settle();
    const track = h.track('video');
    const person = { identity: 'user', trackPublications: new Map([['camera', { source: 'camera', kind: 'video', track }]]) };
    h.rooms[0].remoteParticipants.set('user', person);
    h.rooms[0].handlers.ParticipantConnected();
    h.timers.forEach(fn => fn());
    assert.deepEqual(h.logs, []);
    h.frames[0]();
    assert.deepEqual(h.logs, ['START_RECORDING']);
});
test('only the current video frame can satisfy readiness after unsubscribe', async () => {
    const h = harness(); await settle();
    const first = h.track('video');
    const pub = { source: 'camera', kind: 'video', trackSid: 'same', track: first };
    const person = { identity: 'user', trackPublications: new Map([['camera', pub]]) };
    h.rooms[0].remoteParticipants.set('user', person);
    h.rooms[0].handlers.TrackSubscribed(first, pub, person);
    h.rooms[0].handlers.TrackUnsubscribed(first, pub, person);
    h.frames[0](); h.timers.forEach(fn => fn());
    assert.deepEqual(h.logs, []);
    pub.track = h.track('video');
    h.rooms[0].handlers.TrackSubscribed(pub.track, pub, person);
    h.frames[1]();
    assert.deepEqual(h.logs, ['START_RECORDING']);
});
test('genuinely empty room with only EG_ participant uses the fallback', async () => {
    const h = harness([{ identity: 'EG_recorder', trackPublications: new Map() }]); await settle();
    assert.deepEqual(h.logs, []);
    h.timers.forEach(fn => fn());
    assert.deepEqual(h.logs, ['START_RECORDING']);
});
test('a populated audio-only room starts after its initials render', async () => {
    const h = harness([{ identity: 'user', name: 'Audio user', trackPublications: new Map() }]); await settle();
    assert.equal(h.elements.get('stage').children[0].children[0].textContent, 'AU');
    assert.deepEqual(h.logs, ['START_RECORDING']);
});
for (const kind of ['audio', 'video']) {
    test(`${kind} unsubscribe clears stale media before SDK publication mutation and same-SID replacement attaches`, async () => {
        const h = harness(); await settle();
        const first = h.track(kind), replacement = h.track(kind);
        const pub = { source: kind === 'audio' ? 'microphone' : 'camera', kind, trackSid: 'same-sid', track: first };
        const person = { identity: 'user', name: 'User', trackPublications: new Map([['pub', pub]]) };
        const room = h.rooms[0]; room.remoteParticipants.set('user', person);
        room.handlers.TrackSubscribed(first, pub, person);
        const oldMedia = h.attached[0];
        const oldElement = kind === 'audio' ? oldMedia : h.elements.get('stage').children[0];
        room.handlers.TrackUnsubscribed(first, pub, person); // SDK still exposes first here.
        assert.equal(h.detached.length, 1);
        assert.equal(oldElement.removed, true);
        room.handlers.ActiveSpeakersChanged(); // Must not reattach the stale publication track.
        assert.equal(h.attached.length, 1);
        pub.track = replacement;
        room.handlers.TrackSubscribed(replacement, pub, person);
        assert.equal(h.attached.length, 2);
        assert.notEqual(h.attached[1], oldMedia);
        assert.equal(h.attached[1].played, true);
        room.handlers.Disconnected();
        assert.equal(h.detached.length, 2);
    });
}
test('same-SID subscribed audio replacement detaches the previous track even without an unsubscribe', async () => {
    const h = harness(); await settle();
    const pub = { source: 'microphone', kind: 'audio', trackSid: 'same', track: h.track('audio') };
    const person = { identity: 'user', trackPublications: new Map([['pub', pub]]) };
    h.rooms[0].remoteParticipants.set('user', person);
    h.rooms[0].handlers.TrackSubscribed(pub.track, pub, person);
    pub.track = h.track('audio');
    h.rooms[0].handlers.TrackSubscribed(pub.track, pub, person);
    assert.equal(h.detached.length, 1);
    assert.equal(h.attached.length, 2);
});
test('Egress connection preserves Docker URL, uses safe badge text, silences credential-bearing SDK logs, starts once and ends once', async () => {
    const h = harness(); await settle();
    assert.equal(h.rooms[0].connection.url, 'ws://livekit:7880');
    assert.equal(h.rooms[0].connection.token, 'secret-token');
    assert.equal(h.rooms[0].connection.options.autoSubscribe, true);
    assert.equal(h.elements.get('meeting-title').textContent, '<script>bad</script>');
    assert.deepEqual(h.levels, ['silent']);
    assert.deepEqual(h.logs, []);
    h.timers[0](); h.timers[0]();
    assert.deepEqual(h.logs, ['START_RECORDING']);
    h.rooms[0].handlers.Disconnected(); h.rooms[0].handlers.Disconnected();
    assert.deepEqual(h.logs, ['START_RECORDING', 'END_RECORDING']);
});
test('decoded video starts recording and audio from off-grid participants plays and detaches', async () => {
    let attaches = 0, detaches = 0;
    const track = { attach(el) { attaches++; }, detach() { detaches++; } };
    const people = Array.from({ length: 21 }, (_, i) => ({ identity: `user-${i}`, name: '<img onerror=bad>', isSpeaking: i === 0,
        trackPublications: new Map(i === 0 ? [['camera', { source: 'camera', kind: 'video', track }]] : i === 20 ? [['audio', { trackSid: 'audio', source: 'microphone', kind: 'audio', track }]] : []) }));
    people.push({ identity: 'EG_hidden', trackPublications: new Map([['audio', { trackSid: 'hidden', kind: 'audio', track }]]) });
    const h = harness(people); await settle();
    assert.equal(h.elements.get('stage').children.length, 20);
    assert.equal(h.elements.get('audio').children.length, 1);
    assert.equal(h.elements.get('audio').children[0].played, true);
    assert.deepEqual(h.logs, []);
    h.frames[0](); h.frames[0]();
    assert.deepEqual(h.logs, ['START_RECORDING']);
    assert.equal(attaches, 2);
    h.rooms[0].handlers.Disconnected();
    assert.equal(detaches, 2);
});
