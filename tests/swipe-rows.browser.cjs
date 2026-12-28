// Phone row swipe (ipop.phone.swipeRows, used by NotificationListPhone) with REAL touch input through CDP
// Input.dispatchTouchEvent, the real stylesheets and the real ph-kit.js. Synthetic origin, no server.
// Regression: the 350 ms "just swiped" timer read `row` after it was nulled, so every swipe threw
// "Cannot set properties of null (setting '_swJust')" and the row swallowed its next tap.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const WWW = path.join(__dirname, '../src/IPop.Web/wwwroot');
const read = f => fs.readFileSync(path.join(WWW, f), 'utf8');
const CSS = [...read('index.html').matchAll(/<link rel="stylesheet" href="(css\/[^"?]+)/g)].map(m => read(m[1])).join('\n');

const row = key => `<div class="m-nf-sw" data-swipe="" data-nkey="${key}">
  <span class="sw-acts l"><button type="button" class="sw-read" data-a="read">Mark read</button></span>
  <span class="sw-acts r"><button type="button" class="sw-snz" data-a="snooze">Snooze</button><button type="button" class="sw-done" data-a="done">Done</button></span>
  <button type="button" class="sw-fg m-nf-row is-unread"><span class="m-nf-m"><span class="m-nf-l1"><b>Item ${key}</b></span><span class="m-nf-b">Body of ${key}</span></span></button>
</div>`;
const PAGE = `<!doctype html><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><style>${CSS}</style>
<div class="m-nf-list"><div class="ph-group">${row('a')}${row('b')}</div></div>`;

(async () => {
  const browser = await chromium.launch(process.env.PW_CHROME ? { executablePath: process.env.PW_CHROME } : {});
  try {
    const context = await browser.newContext({ viewport: { width: 390, height: 844 }, hasTouch: true, isMobile: true });
    const page = await context.newPage();
    const errors = [];
    page.on('pageerror', e => errors.push(e.message));
    await page.route('http://swipe.test/', r => r.fulfill({ contentType: 'text/html', body: PAGE }));
    await page.goto('http://swipe.test/');
    await page.addScriptTag({ content: read('js/ph-kit.js') });
    await page.evaluate(() => {
      ipop.phone.swipeRows(document.querySelector('.m-nf-list'));
      // Blazor delegates @onclick at the document, so a click the kit swallows never gets here.
      window.acted = [];
      document.addEventListener('click', e => {
        const b = e.target.closest('button'); if (!b) return;
        window.acted.push(`${b.closest('[data-swipe]').dataset.nkey}:${b.dataset.a || 'open'}`);
      });
    });

    const cdp = await context.newCDPSession(page);
    const touch = (type, x, y) => cdp.send('Input.dispatchTouchEvent', { type, touchPoints: type === 'touchEnd' ? [] : [{ x, y }] });
    const centre = async sel => { const b = await page.locator(sel).boundingBox(); return { x: b.x + b.width / 2, y: b.y + b.height / 2 }; };
    const swipe = async (key, dx) => {
      const { x, y } = await centre(`[data-nkey="${key}"]`);
      await touch('touchStart', x - dx / 2, y);
      for (let i = 1; i <= 10; i++) await touch('touchMove', x - dx / 2 + dx * i / 10, y);
      // Rest before lifting: lifting a moving finger is a fling, and Chromium itself then eats the next tap.
      await page.waitForTimeout(100);
      await touch('touchEnd');
    };
    const tap = async sel => { const { x, y } = await centre(sel); await touch('touchStart', x, y); await touch('touchEnd'); };
    const state = () => page.evaluate(() => [...document.querySelectorAll('[data-swipe]')].map(r => r.classList.contains('sw-left') ? 'left' : r.classList.contains('sw-right') ? 'right' : '-'));
    const acted = () => page.evaluate(() => window.acted.splice(0));
    const settle = () => page.waitForTimeout(500); // past the 350 ms window and the 250 ms slide

    for (const [dx, side] of [[-160, 'left'], [160, 'right']]) {
      await swipe('a', dx); await settle();
      assert.deepEqual(await state(), [side, '-'], `swipe ${side} opens row a`);
      assert.deepEqual(errors, [], `swipe ${side} raises no error`);
      assert.deepEqual(await acted(), [], `swipe ${side} is not a tap`);
      // The first tap after the window is a real tap: it closes the row and reaches the row button.
      await tap('[data-nkey="a"] .sw-fg'); await settle();
      assert.deepEqual(await acted(), ['a:open'], `first tap after a ${side} swipe is not swallowed`);
      assert.deepEqual(await state(), ['-', '-']);
    }

    // The revealed action buttons work.
    await swipe('a', -160); await settle();
    await tap('[data-nkey="a"] .sw-done'); await settle();
    assert.deepEqual(await acted(), ['a:done']);

    // Another row touched inside the 350 ms window must not inherit or keep the flag.
    await swipe('a', -160);
    await swipe('b', -160); await settle();
    assert.deepEqual(await state(), ['-', 'left'], 'swiping b closes a');
    await tap('[data-nkey="a"] .sw-fg'); await settle();
    assert.deepEqual(await acted(), ['a:open'], 'row a is not left swallowing taps');

    // A short drag snaps back.
    await swipe('a', -40); await settle();
    assert.deepEqual(await state(), ['-', '-'], 'under the threshold stays closed');
    assert.deepEqual(await acted(), []);

    // A click that arrives right with the swipe (pen / mouse emulation) is still ignored.
    await swipe('a', -160);
    await page.locator('[data-nkey="a"] .sw-fg').evaluate(b => b.click());
    assert.deepEqual(await acted(), [], 'the click that ends a swipe opens nothing');
    assert.deepEqual(await state(), ['left', '-']);

    await settle();
    assert.deepEqual(errors, []);
    console.log('swipe-rows: ok');
  } finally {
    await browser.close();
  }
})().catch(e => { console.error(e); process.exit(1); });
