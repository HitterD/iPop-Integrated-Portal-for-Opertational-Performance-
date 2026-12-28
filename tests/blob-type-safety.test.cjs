// ipop.scriptableType (used by ipop.authBlob2): only types a browser runs as a page/script are rewritten to
// text/plain; Office types that merely contain "xml" keep theirs (PR #33 re-review).
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const src = fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot/js/ipop.js'), 'utf8');
const start = src.indexOf('  scriptableType(type) {');
const end = src.indexOf('  async authBlob2(url, token) {');
assert.ok(start > 0 && end > start, 'scriptableType sits right before authBlob2');
const sandbox = { window: {} };
vm.runInNewContext('window.ipop={' + src.slice(start, end) + '};', sandbox);
const { scriptableType } = sandbox.window.ipop;

test('page and script types are caught in any case, with parameters', () => {
  for (const t of ['text/html', 'TEXT/HTML; charset=utf-8', 'image/svg+xml', 'image/SVG+xml', 'application/xhtml+xml',
    'text/xml', 'application/xml', 'text/javascript', 'application/javascript', 'application/ecmascript'])
    assert.equal(scriptableType(t), true, t);
});

test('Office, PDF, pictures and plain text keep their type', () => {
  for (const t of ['application/vnd.openxmlformats-officedocument.wordprocessingml.document',
    'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet',
    'application/vnd.openxmlformats-officedocument.presentationml.presentation',
    'application/vnd.ms-excel.sheet.macroEnabled.12', 'application/vnd.ms-word.document.macroEnabled.12',
    'application/pdf', 'image/png', 'text/plain', 'text/csv', 'application/octet-stream', '', null, undefined])
    assert.equal(scriptableType(t), false, String(t));
});
