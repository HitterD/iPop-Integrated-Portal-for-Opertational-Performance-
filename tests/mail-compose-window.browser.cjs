// New Message window in real Chromium (BIGIS 209, PR2): real mouse drag on the top-left resize handle, the size remembered
// per device (localStorage) and "Reset size", the phone keeping its full screen, and the attach drop zone with a REAL file
// drag (CDP Input.dispatchDragEvent with paths on disk): "Release to attach N files", folders refused with a message.
// Synthetic origin, no server. The real CSS files are loaded, so a rule the browser drops (BIGIS 209: a stray "*/" in a
// comment made the whole size rule vanish) shows up as a size that never changes.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');

const W = f => path.join(__dirname, '../src/IPop.Web/wwwroot', f);
const PAGE = `<!doctype html><body style="margin:0;height:100vh">
<div class="outlook-composer mc-sheet docked" role="dialog" aria-label="New message">
  <div class="mcw-rsz-wrap"><span class="mcw-badge" role="status" hidden><span class="mcw-size"></span><button type="button" class="mcw-reset" data-act="reset">Reset size</button></span>
    <button type="button" class="mcw-rsz" aria-label="Resize window" tabindex="0"><svg viewBox="0 0 24 24" width="14" height="14"><path d="M4 10l6-6"/></svg></button></div>
  <div class="composer-head"></div>
  <div class="composer-body-wrap">editor</div>
  <div class="mc-attw"><div class="mc-dz"><div class="mc-dz-tx"><b class="off">Drop files here to attach</b><b class="on">Release to attach <span class="mc-dz-n">files</span></b></div></div>
    <input type="file" class="mc-file-input" multiple style="display:none"></div>
  <div class="composer-foot"></div>
</div>`;
const KEY = 'ipop.mail.windowSize.v1';

(async () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'mail-cw-'));
  const file = (name, text) => { const p = path.join(dir, name); fs.writeFileSync(p, text); return p; };
  const pdfA = file('report a.pdf', '%PDF-1.4 a'), pdfB = file('report b.pdf', '%PDF-1.4 b');
  const folder = path.join(dir, 'a folder'); fs.mkdirSync(folder); file('a folder/inside.txt', 'x');
  const browser = await chromium.launch({ headless: true });
  try {
    const page = await browser.newPage({ viewport: { width: 1440, height: 900 } });
    const cdp = await page.context().newCDPSession(page);
    const errors = [];
    page.on('pageerror', e => errors.push(e.message));
    await page.route('http://mail.test/**', route => route.fulfill({ contentType: 'text/html', body: PAGE }));
    const open = async () => {
      await page.goto('http://mail.test/');
      for (const f of ['css/v6/mail-editor.css', 'css/v6/mail-compose-window.css']) await page.addStyleTag({ path: W(f) });
      for (const f of ['js/ipop.js', 'js/mobile.js', 'js/micro.js', 'js/mail-attach.js', 'js/mail-window.js']) await page.addScriptTag({ path: W(f) });
      await page.evaluate(() => {
        const el = document.querySelector('.outlook-composer');
        ipopMailWindow.bind(el);
        ipop.mailBindDropZone(el, '.mc-file-input', 'Drop', 'hint');
        ipopMailAttach.bindDropCount(el);
        window.changes = [];
        document.querySelector('.mc-file-input').onchange = e => window.changes.push({ files: [...e.target.files].map(f => f.name), refused: (ipop._mailRejected || []).map(r => r.error) });
      });
    };
    const size = () => page.evaluate(() => { const r = document.querySelector('.outlook-composer').getBoundingClientRect(); return [Math.round(r.width), Math.round(r.height)]; });
    const handleCenter = async () => { const b = await page.locator('.mcw-rsz').boundingBox(); return [b.x + b.width / 2, b.y + b.height / 2]; };
    const dragHandle = async (dx, dy) => {
      const [x, y] = await handleCenter();
      await page.mouse.move(x, y); await page.mouse.down(); await page.mouse.move(x + dx / 2, y + dy / 2, { steps: 4 }); await page.mouse.move(x + dx, y + dy, { steps: 4 });
      const badge = await page.locator('.mcw-badge').innerText();
      await page.mouse.up();
      return badge;
    };

    // ── default size: the CSS rule is really applied ──
    await open();
    assert.deepEqual(await size(), [880, 640], 'default size');

    // ── real mouse drag from the top-left corner: up/left grows the window, the badge shows the live size ──
    const badge = await dragHandle(-120, -80);
    assert.deepEqual(await size(), [1000, 720]);
    assert.match(badge, /1000 × 720/);
    assert.match(badge, /Reset size/);
    assert.deepEqual(JSON.parse(await page.evaluate(k => localStorage.getItem(k), KEY)), { w: 1000, h: 720 });
    assert.equal(await page.evaluate(() => document.querySelector('.outlook-composer').classList.contains('mcw-resizing')), false, 'resizing class is gone after the drag');

    // ── remembered on this device: a fresh page load opens at the same size ──
    await open();
    assert.deepEqual(await size(), [1000, 720], 'size remembered after reload');

    // ── limits: never below 560 x 420, never beyond the screen (viewport - 48 x viewport - 96) ──
    await dragHandle(1500, 1500);
    assert.deepEqual(await size(), [560, 420]);
    await dragHandle(-1500, -1500);
    assert.deepEqual(await size(), [1392, 804]);

    // ── keyboard: arrow keys resize too, and are remembered ──
    await page.evaluate(k => localStorage.removeItem(k), KEY); await open();
    await page.locator('.mcw-rsz').focus();
    await page.keyboard.press('ArrowLeft'); await page.keyboard.press('ArrowUp');
    assert.deepEqual(await size(), [904, 664]);
    await page.keyboard.press('ArrowRight');
    assert.deepEqual(await size(), [880, 664]);
    assert.deepEqual(JSON.parse(await page.evaluate(k => localStorage.getItem(k), KEY)), { w: 880, h: 664 });

    // ── Reset size: back to the default, nothing remembered ──
    await page.locator('.mcw-reset').evaluate(b => b.click());
    await page.waitForTimeout(100);
    assert.deepEqual(await size(), [880, 640]);
    assert.equal(await page.evaluate(k => localStorage.getItem(k), KEY), null);

    // ── a damaged value in storage is ignored (the window still opens at the default size) ──
    await page.evaluate(k => localStorage.setItem(k, '{"w":"x"'), KEY); await open();
    assert.deepEqual(await size(), [880, 640]);

    // ── the phone keeps its full screen: no handle, and the remembered desktop size is not applied ──
    await page.evaluate(k => localStorage.setItem(k, JSON.stringify({ w: 1000, h: 720 })), KEY);
    await page.setViewportSize({ width: 390, height: 844 });
    await open();
    assert.equal(await page.locator('.mcw-rsz').isVisible(), false, 'no resize handle on the phone');
    assert.equal(await page.evaluate(() => document.querySelector('.outlook-composer').style.getPropertyValue('--mcw-w')), '', 'phone ignores the remembered size');
    await page.evaluate(k => localStorage.removeItem(k), KEY);
    await page.setViewportSize({ width: 1440, height: 900 });

    // ── drop zone with a REAL file drag ──
    await open();
    const dz = await page.locator('.mc-dz').boundingBox();
    const x = dz.x + dz.width / 2, y = dz.y + dz.height / 2;
    const dragOver = async paths => {
      const data = { items: [], files: paths, dragOperationsMask: 1 };
      await cdp.send('Input.dispatchDragEvent', { type: 'dragEnter', x: x - 30, y: y - 20, data });
      await cdp.send('Input.dispatchDragEvent', { type: 'dragOver', x, y, data });
      await page.waitForTimeout(120);
      return data;
    };
    const state = () => page.evaluate(() => ({
      text: document.querySelector('.mc-dz').innerText.replace(/\s+/g, ' ').trim(),
      over: document.querySelector('.outlook-composer').classList.contains('drag-over'),
      offShown: getComputedStyle(document.querySelector('.mc-dz .off')).display !== 'none',
      onShown: getComputedStyle(document.querySelector('.mc-dz .on')).display !== 'none',
    }));
    assert.deepEqual(await state(), { text: 'Drop files here to attach', over: false, offShown: true, onShown: false });

    let data = await dragOver([pdfA, pdfB]);
    const during = await state();
    assert.equal(during.over, true);
    assert.equal(during.text, 'Release to attach 2 files');
    assert.deepEqual([during.offShown, during.onShown], [false, true]);
    await cdp.send('Input.dispatchDragEvent', { type: 'drop', x, y, data });
    await page.waitForTimeout(150);
    assert.deepEqual(await page.evaluate(() => window.changes), [{ files: ['report a.pdf', 'report b.pdf'], refused: [] }]);
    assert.equal((await state()).over, false, 'drag state is gone after the drop');

    await page.evaluate(() => { window.changes = []; });
    data = await dragOver([pdfA]);
    assert.equal((await state()).text, 'Release to attach 1 file');
    await cdp.send('Input.dispatchDragEvent', { type: 'dragCancel', x, y, data });
    await page.waitForTimeout(150);

    // a folder is refused with a message, the file next to it still attaches (never a silent drop)
    await page.evaluate(() => { window.changes = []; });
    data = await dragOver([folder, pdfA]);
    await cdp.send('Input.dispatchDragEvent', { type: 'drop', x, y, data });
    await page.waitForTimeout(150);
    assert.deepEqual(await page.evaluate(() => window.changes), [{ files: ['report a.pdf'], refused: ["Folders can't be attached. Zip it, then attach the zip."] }]);

    assert.deepEqual(errors, []);
    console.log('New Message window passed: default size, real-mouse resize from the corner, remembered per device, limits, keyboard, Reset size, damaged storage, phone untouched, real-file drop zone (count, folders refused).');
  } finally { await browser.close(); fs.rmSync(dir, { recursive: true, force: true }); }
})().catch(error => { console.error(error); process.exitCode = 1; });
