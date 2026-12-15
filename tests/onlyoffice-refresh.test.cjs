// PR #24 review note: an editor open for more than 24 h must be able to refresh its config token.
const test = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');
const orf = require(path.join(__dirname, '..', 'src', 'IPop.Web', 'wwwroot', 'js', 'onlyoffice-refresh.js'));

test('install adds onRequestRefreshFile before calling the original initOnlyOffice', () => {
  const calls = [];
  const ipop = { _onlyOfficeInstances: {}, initOnlyOffice(id, url, cfg, helper, phone) { calls.push({ id, url, cfg, helper, phone }); return true; } };
  orf.install(ipop);
  orf.install(ipop);   // idempotent
  const cfg = { document: {} };
  const helper = { invokeMethodAsync: async () => null };
  assert.equal(ipop.initOnlyOffice('host', 'https://x/onlyoffice', cfg, helper, false), true);
  assert.equal(calls.length, 1);
  assert.equal(typeof calls[0].cfg.events.onRequestRefreshFile, 'function');
});

test('without a Blazor helper the config is left alone', () => {
  const ipop = { initOnlyOffice() { return true; } };
  orf.install(ipop);
  const cfg = {};
  ipop.initOnlyOffice('host', 'u', cfg, null, false);
  assert.equal(cfg.events, undefined);
});

test('the handler fetches a new config and passes it to editor.refreshFile without serverUrl', async () => {
  const refreshed = [];
  const editor = { refreshFile: (c) => refreshed.push(c) };
  const helper = { invokeMethodAsync: async (name) => { assert.equal(name, 'RefreshEditorConfig'); return { token: 'new', serverUrl: 'https://x', document: { key: 'k' } }; } };
  assert.equal(await orf.refreshHandler(() => editor, helper)(), true);
  assert.deepEqual(refreshed, [{ token: 'new', document: { key: 'k' } }]);
});

test('the handler gives up quietly when the editor is gone or Blazor has no config', async () => {
  assert.equal(await orf.refreshHandler(() => null, { invokeMethodAsync: async () => ({}) })(), false);
  assert.equal(await orf.refreshHandler(() => ({ refreshFile() {} }), { invokeMethodAsync: async () => null })(), false);
  assert.equal(await orf.refreshHandler(() => ({ refreshFile() {} }), { invokeMethodAsync: async () => { throw new Error('closed'); } })(), false);
});
