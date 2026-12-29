const test = require('node:test');
const assert = require('node:assert/strict');
const chat = require('../src/IPop.Web/wwwroot/js/meeting-chat.js');

const encode = value => new TextEncoder().encode(JSON.stringify(value));
const message = { id: '11111111-1111-4111-8111-111111111111', userId: '22222222-2222-4222-8222-222222222222', name: 'Budi', text: 'halo', sentAt: '2026-10-12T03:14:00Z', kind: 'text' };
const image = { id: '33333333-3333-4333-8333-333333333333', name: 'cpu.png', size: 1200, mime: 'image/png', width: 1280, height: 800 };

test('chat parser validates bounded fields and returns plain text, ignoring extra fields', () => {
    assert.deepEqual(chat.parse(encode({ ...message, extra: 'ignored' })), message);
    assert.deepEqual(chat.parse(encode({ ...message, userId: '00000000-0000-0000-0000-000000000000', name: '', kind: 'system' })), { ...message, userId: '00000000-0000-0000-0000-000000000000', name: '', kind: 'system' });
    for (const value of [null, [], {}, { ...message, id: 'not-a-guid' }, { ...message, userId: 'NIK' }, { ...message, name: 'a'.repeat(257) }, { ...message, text: 'a'.repeat(2001) }, { ...message, text: '' }, { ...message, sentAt: 'tomorrow' }, { ...message, kind: 'html' }]) assert.equal(chat.parse(encode(value)), null);
    assert.equal(chat.parse(new Uint8Array(20000)), null);
    assert.equal(chat.parse(new Uint8Array([255])), null);
});
test('chat parser rejects non-string Guid fields instead of accepting JSON coercion', () => {
    assert.equal(chat.parse(encode({ ...message, id: [message.id] })), null);
    assert.equal(chat.parse(encode({ ...message, userId: [message.userId] })), null);
});
test('pictures pass with their known fields only; a strange list leaves the text', () => {
    const line = chat.parse(encode({ ...message, textIsNote: true, images: [{ ...image, url: 'javascript:1' }] }));
    assert.deepEqual(line, { ...message, textIsNote: true, images: [image] });
    for (const images of [[], [{ ...image, id: 'x' }], [{ ...image, mime: 'image/svg+xml' }], [{ ...image, width: '1' }], Array(6).fill(image), 'x'])
        assert.deepEqual(chat.parse(encode({ ...message, images })), message);
});
test('a deletion is a message id or nothing', () => {
    assert.equal(chat.parseDeleted(encode({ id: message.id })), message.id);
    for (const value of [null, {}, { id: 5 }, { id: 'x' }]) assert.equal(chat.parseDeleted(encode(value)), null);
});
test('files are sorted into five pictures and reasons', () => {
    const png = (name, size = 10) => ({ name, size, type: 'image/png' });
    const { ok, refused } = chat.sort([png('a.png'), { name: 'b.svg', size: 9, type: 'image/svg+xml' }, png('big.png', 14.2 * 1048576), png('c.png'), png('d.png')], 3);
    assert.deepEqual(ok.map(f => f.name), ['a.png', 'c.png']);
    assert.deepEqual(refused, [
        { name: 'b.svg', reason: 'can’t be sent. Use JPG, PNG, WebP or GIF.' },
        { name: 'big.png', reason: 'is 14.2 MB. The limit is 10 MB per image.' },
        { name: '5 images at a time.', reason: '1 not added.' }]);
    assert.equal(chat.sort([png('x.png', 10 * 1048576)], 0).ok.length, 1);
    assert.match(chat.sort([png('x.png', 10 * 1048576 + 1)], 0).refused[0].reason, /10\.1 MB/);
});
