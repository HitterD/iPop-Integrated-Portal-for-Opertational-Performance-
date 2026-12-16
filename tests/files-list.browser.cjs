// Files list (item 62, group 6) with REAL input in Chromium: mouse wheel, mouse drag (lasso), native drag-and-drop and
// keys, against the real files.js, ipop.js and lucide.min.js. Synthetic origin, no server, no NAS.
// The page stands in for Blazor's <Virtualize>: 5,000 entries, ~40 row elements reused by position on scroll, and the
// icon name changed with setAttribute, which is what Blazor does to a reused row. PR #39 review: after a wheel scroll the
// rows kept the previous item's icon (a PDF row showed the folder icon) and icon view drew tiles with no icon at all.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const WWW = path.join(__dirname, '../src/IPop.Web/wwwroot');
const N = 5000, ROW = 32, DRAWN = 40;
const PAGE = `<!doctype html><body style="margin:0">
<button id="outside">shell button</button>
<div class="files-page fx" id="root">
  <div class="fx-body"><div class="fx-content" data-fx-content style="height:640px;width:900px;overflow:auto;position:relative">
    <div class="fx-list"><div class="fx-head" style="height:28px">Name</div>
      <div class="fx-rows" data-fx-rows><div id="top"></div><div id="win"></div><div id="bottom"></div></div>
    </div>
  </div></div>
</div>
<script>
  // Item i: every 10th is a folder (drop target), the rest PDFs.
  const N = ${N}, ROW = ${ROW}, DRAWN = ${DRAWN};
  const name = i => i % 10 === 9 ? 'Folder ' + String(i).padStart(5, '0') : 'Document ' + String(i).padStart(5, '0') + '.pdf';
  // Not periodic, so a row reused at any offset would show another item's icon if it were not redrawn.
  const ICONS = ['file-text', 'file-spreadsheet', 'image', 'file-archive', 'presentation', 'file', 'music'];
  const icon = i => i % 10 === 9 ? 'folder' : ICONS[(i * i + 3 * i) % 7];
  const win = document.getElementById('win'), box = document.querySelector('[data-fx-content]');
  for (let k = 0; k < DRAWN; k++) {
    const row = document.createElement('div');
    row.className = 'fx-item'; row.style.cssText = 'height:32px;display:flex;align-items:center;gap:8px';
    row.innerHTML = '<span class="c-name"><span class="fx-icon"><i></i></span><span class="fx-name"></span></span><span class="c-date" style="margin-left:auto;width:300px">date</span>';
    win.appendChild(row);
  }
  window.draw = () => {
    const start = Math.min(N - DRAWN, Math.max(0, Math.floor(box.scrollTop / ROW) - 4));
    document.getElementById('top').style.height = start * ROW + 'px';
    document.getElementById('bottom').style.height = (N - start - DRAWN) * ROW + 'px';
    [...win.querySelectorAll(":scope > .fx-item")].forEach((row, k) => {
      const i = start + k, dir = i % 10 === 9;
      row.setAttribute('data-fx-item', 'spj:/s/' + name(i));
      row.setAttribute('data-fx-idx', String(i));
      row.setAttribute('draggable', 'true');
      if (dir) { row.setAttribute('data-drop-server', 'spj'); row.setAttribute('data-drop-path', '/s/' + name(i)); }
      else { row.removeAttribute('data-drop-server'); row.removeAttribute('data-drop-path'); }
      row.querySelector('i').setAttribute('data-lucide', icon(i));
      row.querySelector('.fx-name').textContent = name(i);
    });
  };
  box.addEventListener('scroll', () => draw());
  draw();
</script>`;

const calls = [];
(async () => {
  const browser = await chromium.launch({ headless: true });
  try {
    const page = await browser.newPage({ viewport: { width: 1000, height: 800 } });
    const errors = [];
    page.on('pageerror', e => errors.push(e.message));
    await page.route('http://files.test/**', route => {
      const u = new URL(route.request().url());
      if (u.pathname === '/') return route.fulfill({ contentType: 'text/html', body: PAGE });
      const file = path.join(WWW, u.pathname);
      return route.fulfill({ contentType: 'text/javascript', body: fs.readFileSync(file, 'utf8') });
    });
    await page.goto('http://files.test/');
    await page.exposeFunction('dotnetCall', (method, args) => { calls.push({ method, args }); });
    for (const f of ['lucide.min.js', 'ipop.js']) await page.addScriptTag({ path: path.join(WWW, 'js', f) });
    await page.addScriptTag({ type: 'module', content: `
      import * as fx from '/js/files.js';
      window.fx = fx;
      fx.attach(document.getElementById('root'), { invokeMethodAsync: (m, ...a) => { window.dotnetCall(m, a); return Promise.resolve(null); } });
      window.fxReady = true;` });
    await page.waitForFunction(() => window.fxReady);
    await page.evaluate(() => window.ipop.icons(document));
    const last = m => [...calls].reverse().find(c => c.method === m);
    const settle = () => page.evaluate(() => new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r))));
    const iconCheck = () => page.evaluate(() => [...document.querySelectorAll('#root i[data-lucide]')].map(i => ({
      want: i.getAttribute('data-lucide'), got: i.querySelector('svg')?.getAttribute('data-lucide') ?? null })));

    // 1. Real wheel scroll over 5,000 entries: every drawn row shows its own icon.
    await page.mouse.move(400, 300);
    for (let k = 0; k < 60; k++) { await page.mouse.wheel(0, 160); await page.waitForTimeout(8); }
    await page.waitForTimeout(150);   // check while the smooth scroll may still be moving, then again once it stopped
    let moving = await iconCheck();
    assert.deepEqual(moving.filter(x => x.got !== x.want), [], 'icons are right while the list scrolls');
    await settle(); await page.waitForTimeout(400);
    let icons = await iconCheck();
    const top = await page.evaluate(() => document.querySelector('[data-fx-content]').scrollTop);
    assert.ok(top > 5000, `the wheel scrolled the list (scrollTop ${top})`);
    assert.equal(icons.length, DRAWN);
    assert.deepEqual(icons.filter(x => x.got !== x.want), [], 'no row keeps a stale or missing icon after a wheel scroll');
    for (let k = 0; k < 40; k++) { await page.mouse.wheel(0, 640); }
    await page.waitForTimeout(600); await settle();
    icons = await iconCheck();
    assert.deepEqual(icons.filter(x => x.got !== x.want), [], 'still right deep in the list');

    // 2. Icon view: a new line of tiles arrives as new <i> elements; they get icons too.
    await page.evaluate(() => {
      const line = document.createElement('div');
      line.className = 'fx-grid-line';
      line.innerHTML = Array.from({ length: 6 }, (_, k) => `<div class="fx-item"><span class="fx-icon"><i data-lucide="${k % 2 ? 'file-text' : 'folder'}"></i></span></div>`).join('');
      document.getElementById('win').prepend(line);
    });
    await settle();
    icons = await iconCheck();
    assert.deepEqual(icons.filter(x => x.got !== x.want), [], 'tiles added by a virtual render get their icons');
    await page.evaluate(() => document.querySelector('.fx-grid-line').remove());

    // 3. Keys (real key presses). Backspace and Alt+Up go up, Alt+Left goes back, letters select by name, Ctrl+C copies.
    await page.evaluate(() => document.activeElement?.blur());
    calls.length = 0;
    await page.keyboard.press('Backspace');
    await page.keyboard.press('Alt+ArrowUp');
    await page.keyboard.press('Alt+ArrowLeft');
    await page.keyboard.press('ArrowDown');
    await page.keyboard.press('Control+c');
    await page.keyboard.type('do');
    await page.waitForTimeout(50);
    const keys = calls.filter(c => c.method === 'OnKey').map(c => c.args[0]);
    assert.deepEqual(keys, ['Up', 'Up', 'Back', 'ArrowDown', 'c']);
    assert.deepEqual(calls.filter(c => c.method === 'OnTypeSelect').map(c => c.args[0]), ['d', 'do']);
    await page.waitForTimeout(1000);   // the type-to-select buffer resets
    calls.length = 0;
    await page.focus('#outside');
    await page.keyboard.type('x');
    assert.equal(calls.filter(c => c.method === 'OnTypeSelect').length, 0, 'typing on the shell outside Files does not select rows');
    // An open status popover is an overlay: keys don't reach the list behind it.
    await page.evaluate(() => { document.activeElement?.blur(); const p = document.createElement('div'); p.className = 'p62-pop'; p.id = 'pop'; document.body.appendChild(p); });
    await page.keyboard.press('ArrowDown');
    await page.keyboard.type('a');
    assert.equal(calls.length, 0, 'keys are ignored while the status popover is open');
    await page.evaluate(() => document.getElementById('pop').remove());

    // 4. Lasso with the real mouse, from a row's date area (not its name) down over three more rows.
    await page.evaluate(() => { const b = document.querySelector('[data-fx-content]'); b.scrollTop = 0; });
    await settle();
    calls.length = 0;
    const r0 = await page.locator('.fx-item[data-fx-idx="2"] .c-date').boundingBox();
    await page.mouse.move(r0.x + 100, r0.y + 8);
    await page.mouse.down();
    await page.mouse.move(r0.x + 150, r0.y + 40, { steps: 5 });
    await page.mouse.move(r0.x + 160, r0.y + 3 * ROW + 10, { steps: 5 });
    await page.mouse.up();
    await page.waitForTimeout(50);
    assert.ok(last('OnLassoStart'), 'the lasso started');
    const lasso = last('OnLasso').args;
    assert.deepEqual([lasso[0], lasso[1]], [2, 5], 'lines 2..5 are covered');
    assert.ok(last('OnLassoEnd'), 'the lasso ended');

    // 5. Native drag-and-drop of a file row onto a folder row (Chromium's own drag events).
    calls.length = 0;
    await page.locator('.fx-item[data-fx-idx="3"] .fx-name').dragTo(page.locator('.fx-item[data-fx-idx="9"]'));
    await page.waitForTimeout(50);
    assert.equal(last('OnDragStart')?.args[0], 'spj:/s/Document 00003.pdf');
    assert.deepEqual(last('OnDropItems')?.args, ['spj:/s/Document 00003.pdf', 'spj', '/s/Folder 00009', false]);

    // 6. Scroll per folder: Back returns to where the list was; a new folder starts at the top.
    const scrollTop = () => page.evaluate(() => document.querySelector('[data-fx-content]').scrollTop);
    await page.evaluate(() => window.fx.folderShown('spj:/s', false));
    await page.mouse.move(400, 300);
    for (let k = 0; k < 60; k++) await page.mouse.wheel(0, 160);
    let was = -1;   // smooth wheel scrolling settles: wait until the position stops moving
    for (let now = await scrollTop(); now !== was; now = await scrollTop()) { was = now; await page.waitForTimeout(200); }
    assert.ok(was > 5000);
    // Opening a folder: the page itself scrolls the list (a reveal, Virtualize spacers) before it reports leaving it.
    // That scroll must not become the saved position (PR #39 re-review: Back landed one screen too high).
    const visible = await page.evaluate(() => {
      const box = document.querySelector('[data-fx-content]').getBoundingClientRect();
      return [...document.querySelectorAll('.fx-item')].find(r => { const b = r.getBoundingClientRect(); return b.top > box.top + 40 && b.bottom < box.bottom - 10; }).dataset.fxIdx;
    });
    await page.locator(`.fx-item[data-fx-idx="${visible}"] .fx-name`).dblclick();   // real double-click: opening starts
    await page.evaluate(() => { const b = document.querySelector('[data-fx-content]'); b.scrollTop -= b.clientHeight; });
    await page.waitForTimeout(50);
    await page.evaluate(() => window.fx.folderLeaving());
    await page.evaluate(() => window.fx.folderShown('spj:/s/Folder 00009', false));
    assert.equal(await scrollTop(), 0, 'a folder opened for the first time starts at the top');
    await page.evaluate(() => window.fx.folderLeaving());
    await page.evaluate(() => window.fx.folderShown('spj:/s', true));
    await settle();
    assert.equal(await scrollTop(), was, 'Back restores the scroll position');

    assert.deepEqual(errors, []);
    console.log('files-list.browser: wheel icons, tiles, keys, lasso, drag-and-drop, scroll memory: ok');
  } finally {
    await browser.close();
  }
})().catch(e => { console.error(e); process.exit(1); });
