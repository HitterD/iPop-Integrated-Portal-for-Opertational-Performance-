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

test('when document.body is null it waits for DOMContentLoaded before mounting', () => {
  function el(tag) {
    return {
      tag, style: {}, children: [], textContent: '', hidden: false,
      append(...nodes) { this.children.push(...nodes); },
      addEventListener() {}, removeEventListener() {}, remove() {},
      getBoundingClientRect: () => ({ top: 0, bottom: 0, height: 0 }),
      getClientRects: () => [],
    };
  }
  const appended = [], docListeners = [], store = new Map();
  const body = { className: '', append(...nodes) { appended.push(...nodes); } };
  const doc = {
    body: null,
    documentElement: { clientHeight: 800, getBoundingClientRect: () => ({ top: 0 }) },
    createElement: tag => el(tag),
    querySelector: () => null,
    querySelectorAll: () => [],
    addEventListener(type, fn, opts) { docListeners.push({ type, fn, opts }); },
    removeEventListener() {},
  };
  const window = {
    document: doc,
    location: { search: '?kbdebug=1' },
    navigator: { userAgent: 'iPhone OS 18_0 like Mac OS X', standalone: false },
    screen: { height: 844 },
    innerHeight: 800, scrollY: 0,
    getComputedStyle: () => ({ height: '800', paddingBottom: '0px', getPropertyValue: () => '' }),
    matchMedia: () => ({ matches: false }),
    requestAnimationFrame: cb => { cb(); return 1; },
    cancelAnimationFrame() {},
    addEventListener() {},
    removeEventListener() {},
    sessionStorage: { getItem: k => store.get(k) ?? null, setItem: (k, v) => store.set(k, v), removeItem: k => store.delete(k) },
  };
  vm.runInNewContext(src, { window, setTimeout, clearTimeout });

  assert.equal(appended.length, 0, 'does not mount while document.body is null');
  assert.equal(store.get('ipop-kbdebug'), '1', 'flag is stored');
  const dcl = docListeners.find(l => l.type === 'DOMContentLoaded');
  assert.ok(dcl, 'listens for DOMContentLoaded');
  assert.equal(dcl.opts && dcl.opts.once, true);

  doc.body = body;
  dcl.fn();
  assert.equal(appended.length, 2, 'mounts probe and panel after DOMContentLoaded');
  assert.equal(appended[1].id, 'kb-debug');
});
