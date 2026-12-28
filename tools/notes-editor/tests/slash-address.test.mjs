// Pasting a web address with a path opened the slash menu on top of "Paste as" (every "/" was a command), so Bookmark
// could not be clicked. A "/" that belongs to an address is text; every other "/" still opens the menu.
import test from 'node:test';
import assert from 'node:assert/strict';
import { Window } from 'happy-dom';
import { Editor } from '@tiptap/core';
import StarterKit from '@tiptap/starter-kit';
import { SlashMenu } from '../src/menus.js';

const settle = () => new Promise(r => setTimeout(r, 20));

/// Puts `text` at the cursor in one step, as the URL paste does, and says whether the slash menu came up.
async function slashMenuAfter(text) {
  const win = new Window(); globalThis.window = win; globalThis.document = win.document; globalThis.innerWidth = 1200; globalThis.innerHeight = 800;
  for (const k of ['Node', 'HTMLElement', 'Element', 'MutationObserver', 'getComputedStyle', 'DOMParser']) if (win[k]) globalThis[k] = win[k];
  globalThis.requestAnimationFrame ??= cb => setTimeout(cb, 0);
  const element = win.document.createElement('div'); win.document.body.appendChild(element);
  const editor = new Editor({ element, extensions: [StarterKit.configure({ link: { autolink: true } }), SlashMenu.configure({ host: {} })] });
  try {
    editor.commands.insertContent({ type: 'text', text });
    await settle();
    return !!win.document.querySelector('.nt-slash');
  } finally { editor.destroy(); win.happyDOM.abort(); }
}

for (const text of [
  'https://docs.example/guides/setup',
  'see https://docs.example/guides',
  'https://ipop.santos.co.id/calls/j/482193706#p=483920',
  '(http://docs.example/a',
  'https:/',
  'https://',
  'docs.example/guides/setup',
  'www.example.com/a',
  '192.168.2.89:8080/calls',
]) {
  test(`no slash menu for the address ${text}`, async () => {
    assert.equal(await slashMenuAfter(text), false);
  });
}

for (const text of [
  '/',
  '/head',
  'hello /head',
  'hello/head',
  'Done./quote',
  'v1.2/table',
  'https://docs.example/a /quote',
]) {
  test(`the slash menu still opens for ${text}`, async () => {
    assert.equal(await slashMenuAfter(text), true);
  });
}
