// node --test tests/kb-debug.test.cjs — TEMPORARY with js/kb-debug.js (BIGIS 1059): it must do nothing unless asked.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs'), path = require('node:path'), vm = require('node:vm');
const src = fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot/js/kb-debug.js'), 'utf8');

// `document` throws on any use, so a run that finishes never touched the page.
function load(search, stored) {
  const store = new Map(stored ? [['ipop-kbdebug', '1']] : []), listeners = [];
  const window = {
    document: new Proxy({}, { get(_, k) { throw new Error('touched document.' + String(k)); } }),
    location: { search }, addEventListener: name => listeners.push(name),
    sessionStorage: { getItem: k => store.get(k) ?? null, setItem: (k, v) => store.set(k, v), removeItem: k => store.delete(k) },
  };
  vm.runInNewContext(src, { window });
  return { store, listeners };
}

test('without ?kbdebug=1 the page is not touched and nothing is stored', () => {
  for (const search of ['', '?kbdebug', '?kbdebug=10', '?xkbdebug=1', '?q=1']) {
    const { store, listeners } = load(search);
    assert.equal(store.size, 0, search);
    assert.deepEqual(listeners, ['click'], 'only the link listener');
  }
});

test('?kbdebug=1 or the stored flag starts the panel, ?kbdebug=0 clears it', () => {
  assert.throws(() => load('?kbdebug=1'), /touched document/);
  assert.throws(() => load('', true), /touched document/);
  assert.equal(load('?a=1&kbdebug=0', true).store.size, 0);
});
