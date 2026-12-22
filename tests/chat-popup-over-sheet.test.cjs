// On phones the chat popup sits at the bottom edge, where sheets and dialogs keep their buttons (Notes
// "Page actions" > Delete, call controls, the Undo toast in a full-screen call). It waits while one is open.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const css = fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot/css/v6/notif-toast.css'), 'utf8');
const rule = css.match(/body:has\(([^{}]*)\)\s*\.ncp-corner-stack\s*\{\s*display:\s*none;\s*\}/);

test('the phone chat popup is hidden while a sheet or dialog is open', () => {
  assert.ok(rule, 'rule exists');
  for (const open of ['[role="dialog"]', '[role="alertdialog"]', '[aria-modal="true"]'])
    assert.ok(rule[1].includes(open), open);
});

test('dialogs that stay in the page do not hide the popup', () => {
  // The popup card is itself a dialog; the others are closed or minimised but still rendered.
  for (const idle of ['.ncp-card', '.profile-sheet:not(.on)', '.drawer:not(.on)', '.mr-hidden', '.outlook-composer.minimized'])
    assert.ok(rule[1].includes(idle), idle);
});

test('the tour invite steps aside for the popup instead of hiding it', () => {
  assert.ok(rule[1].includes('.tut-invite'), 'excluded from the hiding list');
  assert.match(css, /body:has\(\.ncp-corner-stack\)\s*\.tut-invite\s*\{\s*visibility:\s*hidden;\s*\}/);
});
