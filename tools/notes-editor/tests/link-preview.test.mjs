// A meeting link carries its passcode in the fragment (#p=…) because browsers never send a fragment to a server. Link cards
// in Notes (bookmark blocks and whiteboard cards) put the whole link in GET /api/link-preview?url=…, so the passcode reached
// every proxy log on the way. Asserted here: the request that would leave the browser, and that the link people saved and
// click is still the one they pasted.
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { Window } from 'happy-dom';
import { Editor } from '@tiptap/core';
import StarterKit from '@tiptap/starter-kit';
import { NoteBookmark } from '../src/rich.js';

const PASSCODE = '483920';
const MEETINGS = [
  `https://ipop.santos.co.id/calls/j/482193706#p=${PASSCODE}`,
  'https://ipop.santos.co.id/calls/j/482193706',
  `https://ipop.santos.co.id/calls/j/482193706/?x=1#p=${PASSCODE}`,
  `HTTPS://IPOP.SANTOS.CO.ID/Calls/J/482193706#p=${PASSCODE}`,
  `http://192.168.2.89:8080/calls/j/482193706#p=${PASSCODE}`,
  `https://ipop-staging.example/calls/j/482193706#p=${PASSCODE}`,
  `https://ipop.santos.co.id/calls/j/482193706%23p=${PASSCODE}`,
  `https://ipop.santos.co.id/%63alls/j/482193706#p=${PASSCODE}`,
  `https://ipop.santos.co.id/calls%2Fj%2F482193706%23p%3D${PASSCODE}`,
];
const PAGE = `https://docs.example/page?a=1#p=${PASSCODE}`;
const SENT = '/api/link-preview?url=https%3A%2F%2Fdocs.example%2Fpage%3Fa%3D1';
const tick = () => new Promise(r => setTimeout(r, 0));

function mountBookmarks(urls) {
  const win = new Window(); globalThis.window = win; globalThis.document = win.document;
  for (const k of ['Node', 'HTMLElement', 'Element', 'MutationObserver', 'getComputedStyle', 'DOMParser']) if (win[k]) globalThis[k] = win[k];
  globalThis.requestAnimationFrame ??= cb => setTimeout(cb, 0);
  const sent = [], opened = [];
  win.open = url => { opened.push(url); };
  // Answers like the server: its url has no fragment.
  const host = { fetch: async path => { sent.push(path); return { ok: true, status: 200, json: async () => ({ url: 'https://docs.example/page', kind: 'external', title: 'Docs' }) }; } };
  const element = win.document.createElement('div'); win.document.body.appendChild(element);
  const content = { type: 'doc', content: urls.map(url => ({ type: 'noteBookmark', attrs: { url } })) };
  const editor = new Editor({ element, content, extensions: [StarterKit, NoteBookmark.configure({ host: () => host })] });
  const saved = () => editor.getJSON().content.filter(n => n.type === 'noteBookmark').map(n => n.attrs.url);
  const done = () => { editor.destroy(); win.happyDOM.abort(); };
  return { sent, opened, element, saved, done };
}

test('a bookmark asks for a preview without the fragment, and keeps the whole link', async () => {
  const m = mountBookmarks([PAGE, 'https://docs.example/page?a=1#other']);
  try {
    await tick(); await tick();
    assert.deepEqual(m.sent, [SENT]);   // one request: fragments share the cache entry
    const card = m.element.querySelector('a.nt-bm');
    assert.equal(card.querySelector('.t').textContent, 'Docs');
    assert.deepEqual(m.saved(), [PAGE, 'https://docs.example/page?a=1#other']);
    assert.equal(card.getAttribute('href'), PAGE);
    card.click();
    assert.deepEqual(m.opened, [PAGE]);
  } finally { m.done(); }
});

test('a bookmark of a meeting link is never previewed, and still opens with its passcode', async () => {
  const m = mountBookmarks(MEETINGS);
  try {
    await tick(); await tick();
    assert.deepEqual(m.sent, []);
    assert.deepEqual(m.saved(), MEETINGS);
    m.element.querySelector('a.nt-bm').click();
    assert.deepEqual(m.opened, [MEETINGS[0]]);
  } finally { m.done(); }
});

async function drawPreview() {
  const { createDrawLinkPreview } = await import('../src/link-preview.js');
  const sent = [];
  const preview = createDrawLinkPreview(async path => { sent.push(path); return { status: 200, json: async () => ({ kind: 'external', title: 'Docs', image: '/img' }) }; });
  return { preview, sent };
}

test('a whiteboard link card asks without the fragment', async () => {
  const { preview, sent } = await drawPreview();
  assert.deepEqual(await preview(PAGE), { title: 'Docs', site: null, image: '/img' });
  assert.deepEqual(sent, [SENT]);
});

test('a whiteboard link card of a meeting link gets no preview and sends nothing', async () => {
  const { preview, sent } = await drawPreview();
  for (const url of MEETINGS) assert.equal(await preview(url), null, url);
  assert.deepEqual(sent, []);
});

test('link-preview.js is the only place that calls the preview endpoint', () => {
  const src = join(import.meta.dirname, '../src');
  const callers = readdirSync(src).filter(f => readFileSync(join(src, f), 'utf8').includes('/api/link-preview'));
  assert.deepEqual(callers, ['link-preview.js']);
});
