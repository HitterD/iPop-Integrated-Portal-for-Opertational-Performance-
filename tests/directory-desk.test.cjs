// node tests/directory-desk.test.cjs — the "Loading more people" placeholders only move while they are on screen.
// A shimmer that runs below the fold keeps the main thread busy on an idle Directory.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const WWW = path.join(__dirname, '..', 'src', 'IPop.Web', 'wwwroot');
const load = () => import('data:text/javascript;base64,' + fs.readFileSync(path.join(WWW, 'js', 'directory-desk.js')).toString('base64'));

const observers = [];
globalThis.IntersectionObserver = class {
  constructor(callback, options = {}) { this.callback = callback; this.options = options; this.targets = new Set(); observers.push(this); }
  observe(el) { this.targets.add(el); }
  disconnect() { this.targets.clear(); }
  emit(isIntersecting) { this.callback([...this.targets].map(target => ({ target, isIntersecting }))); }
};
globalThis.document = { addEventListener() { }, removeEventListener() { }, querySelector: () => null, body: null, activeElement: null };
globalThis.addEventListener = () => { };
globalThis.removeEventListener = () => { };

const placeholder = () => {
  const classes = new Set();
  return { classes, classList: { toggle: (name, on) => { if (on) classes.add(name); else classes.delete(name); }, add: n => classes.add(n), remove: n => classes.delete(n) } };
};
const list = end => ({ end, addEventListener() { }, removeEventListener() { }, querySelector() { return this.end; } });
// The observer that watches what is on screen now: the one without the 600 px "load the next page" margin.
const onScreen = el => observers.find(o => !o.options.rootMargin && o.targets.has(el));

test('the placeholders are marked seen only while they are on screen', async () => {
  const { sync, stop } = await load();
  const end = placeholder(), scroller = list(end);
  sync({}, scroller, false);
  const watcher = onScreen(end);
  assert.ok(watcher, 'the placeholder rows are watched, also while no next page is being asked for');
  watcher.emit(true);
  assert.ok(end.classes.has('seen'));
  watcher.emit(false);
  assert.ok(!end.classes.has('seen'), 'a new page pushed them below the fold');

  const again = placeholder();
  scroller.end = again;
  sync({}, scroller, false);
  assert.ok(onScreen(again), 'placeholders drawn again after a reload are watched too');
  assert.ok(!onScreen(end));

  stop();
  assert.ok(!onScreen(again), 'leaving the page stops watching');
});

test('placeholders that are not seen do not animate', () => {
  const css = fs.readFileSync(path.join(WWW, 'css', 'v6', 'directory.css'), 'utf8');
  assert.match(css, /\.dx-endless:not\(\.seen\) \.skel\s*\{\s*animation:\s*none;?\s*\}/);
});
