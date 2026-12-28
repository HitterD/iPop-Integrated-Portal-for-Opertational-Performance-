// Chat message toolbar (React / Reply / Pin / More) with REAL mouse movement in Chromium (BIGIS 97, synthetic origin, no server).
// The page loads the real stylesheets in index.html's order plus the real micro.js (tooltips) around the markup Blazor renders
// (ChatMessageRow.razor / MessageBubble.razor). Bug on main: the bar sat 5px off the bubble and was shown by :hover alone, so a
// cursor on its way from the bubble to a button crossed the gap, :hover dropped and the bar vanished; the reply quote's native
// title tooltip then covered the bar. Moves are Playwright mouse.move with steps (never dispatchEvent).
// CHAT_TOOLBAR_ONLY=<text> runs only the cases whose name contains it (stress loops under a CPU burner).
// CHAT_TOOLBAR_WWW points at another wwwroot (a checkout of main) to prove the suite goes red there; PW_CHROME picks a local Chrome.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const WWW = path.resolve(process.env.CHAT_TOOLBAR_WWW || path.join(__dirname, '../src/IPop.Web/wwwroot'));
const INDEX = fs.readFileSync(path.join(WWW, 'index.html'), 'utf8');
const SHEETS = [...INDEX.matchAll(/<link rel="stylesheet" href="(css\/[^"?]+)(\?v=[^"]*)?"/g)].map(m => m[1]);

const SVG = '<svg class="lucide" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true"><circle cx="12" cy="12" r="9"/></svg>';
const tools = (pinned) => `<div class="msg-hover-actions v6-msg-tools">
  <button type="button" class="act-btn" data-mi-tip="React" aria-label="React">${SVG}</button>
  <button type="button" class="act-btn" data-mi-tip="Reply" aria-label="Reply">${SVG}</button>
  <button type="button" class="act-btn${pinned ? ' pinned' : ''}" data-mi-tip="Pin message" aria-label="Pin message">${SVG}</button>
  <button type="button" class="act-btn" data-mi-tip="More" aria-label="More options">${SVG}</button></div>`;
const quote = '<button type="button" class="reply-quote rq-link" data-mi-tip="Go to the original message" data-mi-tip-delay="500" aria-description="Go to the original message"><span class="rq-name">Rina Kartika</span>Stok gudang B aman</button>';
const row = (id, cls, inner) => `<div data-msg-id="${id}" tabindex="-1" class="msg ${cls}">${tools()}<div class="msg-inner"><div class="bubble-wrap">${inner}</div></div></div>`;
const text = (t) => `<div class="bubble bmeta-text"><div class="message-text">${t}<span class="bmeta ghost" aria-hidden="true"><span class="t">09:12</span></span></div></div>`;
const PAGE = `<!doctype html><html data-theme="light" class="theme-xmas"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">${SHEETS.map(h => `<link rel="stylesheet" href="/${h}">`).join('')}</head>
<body><div id="app"><div class="chat-area m-detail" style="height:100vh">
  <div class="room-pane"></div>
  <div class="conv-pane"><div class="conv-body-flex"><div class="conv-chat-flow"><div class="messages" id="list">
    ${row('m1', 'recv grp-single', text('Stok gudang B aman'))}
    ${row('m2', 'sent grp-single', text('Siap, saya kirim fotonya'))}
    ${row('m3', 'recv grp-single', `<div class="bubble bmeta-text">${quote}<div class="message-text">ini adik bang<span class="bmeta ghost" aria-hidden="true"><span class="t">09:14</span></span></div></div>`)}
    ${row('m4', 'recv grp-single', '<div class="bubble has-media-and-text"><div class="msg-attachments"><div class="att-grid g-1"><button type="button" class="media-tile img-tile landscape" style="width:300px;height:200px;background:#8a9a88"></button></div></div><div class="message-text">Foto gudang B</div></div>')}
    ${row('m5', 'sent grp-single', text('Oke, terima kasih'))}
  </div></div></div></div></div></div>
<script src="/js/micro.js"></script></body></html>`;

const near = (a, b, tol, msg) => assert.ok(Math.abs(a - b) <= tol, `${msg}: ${a} vs ${b}`);
const box = (page, sel) => page.locator(sel).first().boundingBox();
const mid = (b) => ({ x: b.x + b.width / 2, y: b.y + b.height / 2 });
const wait = (page, ms) => page.waitForTimeout(ms);
const visibleBars = (page) => page.evaluate(() => [...document.querySelectorAll('#list .v6-msg-tools')]
  .filter(t => { const c = getComputedStyle(t); return c.visibility !== 'hidden' && c.display !== 'none' && +c.opacity > 0.05; })
  .map(t => t.closest('.msg').dataset.msgId));
const barOpacity = (page, id) => page.evaluate(i => { const c = getComputedStyle(document.querySelector(`[data-msg-id="${i}"] .v6-msg-tools`)); return c.visibility === 'hidden' || c.display === 'none' ? 0 : +c.opacity; }, id);
// The fade-in is 120ms. 1s is ~8x that, so a loaded runner passes, but a slowed-down fade-in (e.g. 2s) still turns the suite red.
const FADE_IN_LIMIT_MS = 1000;
/** Waits until the bar is fully open (the 120ms fade-in is over). Asserting "never drops" while it is still fading in reads a rising opacity as a drop. */
const fullyOpen = (page, id) => page.waitForFunction(i => {
  const bar = document.querySelector(`[data-msg-id="${i}"] .v6-msg-tools`), c = getComputedStyle(bar);
  return c.visibility === 'visible' && +c.opacity === 1 && !bar.getAnimations().some(a => a.playState === 'running');
}, id, { timeout: FADE_IN_LIMIT_MS, polling: 20 });
const tipOn = (page) => page.evaluate(() => { const t = document.querySelector('.mi-tip-host'); return t && t.classList.contains('on') ? { text: t.textContent, r: t.getBoundingClientRect().toJSON() } : null; });
const hit = (page, p) => page.evaluate(({ x, y }) => document.elementFromPoint(x, y)?.closest('.act-btn')?.getAttribute('aria-label') || null, p);

/** Real moves from `a` to `b` in `steps` mouse events; calls `each` after every event (the toolbar must survive the whole way). */
async function travel(page, a, b, steps, each) {
  for (let i = 1; i <= steps; i++) {
    await page.mouse.move(a.x + (b.x - a.x) * i / steps, a.y + (b.y - a.y) * i / steps);
    if (each) await each(i);
  }
}

(async () => {
  const browser = await chromium.launch({ headless: true, executablePath: process.env.PW_CHROME || undefined });
  const failures = [];
  const run = async (name, fn) => { if (process.env.CHAT_TOOLBAR_ONLY && !name.includes(process.env.CHAT_TOOLBAR_ONLY)) return; try { await fn(); console.log('ok  ', name); } catch (e) { failures.push(name); console.log('FAIL', name, '\n    ', e.message.split('\n')[0]); } };
  const open = async (size, { dark = false, touch = false } = {}) => {
    const ctx = await browser.newContext({ viewport: size, colorScheme: dark ? 'dark' : 'light', ...(touch ? { hasTouch: true, isMobile: true } : {}) });
    const page = await ctx.newPage();
    page.on('pageerror', e => { throw e; });
    await page.route('http://chat.test/**', route => {
      const u = decodeURIComponent(new URL(route.request().url()).pathname);
      const file = path.join(WWW, u);
      if (u !== '/' && file.startsWith(WWW) && fs.existsSync(file) && fs.statSync(file).isFile())
        return route.fulfill({ contentType: /\.css$/.test(u) ? 'text/css' : 'text/javascript', body: fs.readFileSync(file) });
      return route.fulfill(u === '/' ? { contentType: 'text/html', body: PAGE } : { status: 404, body: '' });
    });
    await page.goto('http://chat.test/');
    await page.evaluate(d => { if (d) document.documentElement.dataset.theme = 'dark'; document.querySelector('#list').scrollTop = 0; }, dark);
    await wait(page, 150);
    if (process.env.CHAT_TOOLBAR_SHOT) await page.screenshot({ path: process.env.CHAT_TOOLBAR_SHOT });
    return { ctx, page };
  };
  const bubble = (id) => `[data-msg-id="${id}"] .bubble`;
  const replyBtn = (id) => `[data-msg-id="${id}"] .act-btn[aria-label="Reply"]`;

  for (const size of [{ width: 1280, height: 720 }, { width: 1366, height: 768 }, { width: 1536, height: 864 }]) {
    for (const dark of [false, true]) {
      const tag = `${size.width}x${size.height}${dark ? ' dark' : ''}`;

      await run(`${tag}: cursor walks bubble -> Reply button on every kind of message, the toolbar never drops`, async () => {
        const { ctx, page } = await open(size, { dark });
        for (const [id, what] of [['m1', 'incoming'], ['m2', 'sent'], ['m3', 'reply'], ['m4', 'photo'], ['m5', 'sent 2']]) {
          await page.locator(bubble(id)).scrollIntoViewIfNeeded();
          const b = await box(page, bubble(id)); const from = mid(b);
          await page.mouse.move(from.x, from.y, { steps: 4 });
          // No fixed sleep: wait for the end of the fade-in, then the walk starts from a bar that is fully open.
          await fullyOpen(page, id).catch(() => { throw new Error(`${what}: toolbar not fully open ${FADE_IN_LIMIT_MS}ms after hover, the fade-in should take 120ms (${JSON.stringify(b)})`); });
          assert.deepEqual(await visibleBars(page), [id], `${what}: toolbar not shown on hover (${JSON.stringify(b)})`);
          const target = mid(await box(page, replyBtn(id)));
          // 40 events over the whole path, ~1.5px apart: the 5/6px gap is crossed by at least three of them.
          await travel(page, from, target, 40, async (i) => {
            const open = await barOpacity(page, id);
            assert.ok(open > 0.95, `${what}: toolbar dropped to ${open} at step ${i}/40`);
          });
          assert.equal(await hit(page, target), 'Reply', `${what}: Reply is not under the cursor`);
          await page.mouse.move(2, 2); await wait(page, 600);
        }
        await ctx.close();
      });

      await run(`${tag}: toolbar sits 6px off the message with a 32px button and 16px icon, both sides`, async () => {
        const { ctx, page } = await open(size, { dark });
        for (const id of ['m1', 'm2']) {
          const from = mid(await box(page, bubble(id))); await page.mouse.move(from.x, from.y, { steps: 3 }); await wait(page, 80);
          const tb = await box(page, `[data-msg-id="${id}"] .v6-msg-tools`), bb = await box(page, bubble(id));
          const gap = id === 'm1' ? tb.x - (bb.x + bb.width) : bb.x - (tb.x + tb.width);
          near(gap, 6, 1.5, `${id}: gap to the bubble`);
          const btn = await box(page, replyBtn(id)); near(btn.width, 32, 0.5, 'button width'); near(btn.height, 32, 0.5, 'button height');
          const ic = await box(page, `${replyBtn(id)} svg`); near(ic.width, 16, 0.5, 'icon width');
          near(tb.y + tb.height / 2, bb.y + bb.height / 2, 3, `${id}: vertically centred on the bubble`);
        }
        await ctx.close();
      });
    }
  }

  await run('the bridge itself is hoverable: a cursor parked in the gap keeps the bar, on both sides', async () => {
    const { ctx, page } = await open({ width: 1366, height: 768 });
    for (const id of ['m1', 'm2']) {
      const bb = await box(page, bubble(id)); await page.mouse.move(bb.x + bb.width / 2, bb.y + bb.height / 2, { steps: 3 }); await wait(page, 80);
      const tb = await box(page, `[data-msg-id="${id}"] .v6-msg-tools`);
      const gapX = id === 'm1' ? (bb.x + bb.width + tb.x) / 2 : (tb.x + tb.width + bb.x) / 2;
      await page.mouse.move(gapX, tb.y + tb.height / 2, { steps: 6 }); await wait(page, 700);
      assert.deepEqual(await visibleBars(page), [id], `${id}: bar left while the cursor rests in the gap`);
      await page.mouse.move(2, 2); await wait(page, 600);
    }
    await ctx.close();
  });

  await run('leaving: the bar stays ~300ms, then fades; coming back inside that window keeps it', async () => {
    const { ctx, page } = await open({ width: 1366, height: 768 });
    await page.evaluate(() => {
      // Polled with setTimeout, not rAF: while only the opacity transition runs, headless Chromium can skip frames for 300-400ms,
      // so an rAF poll saw the bar gone 650-780ms after leaving although it was already below 5% at ~360ms.
      const el = document.querySelector('[data-msg-id="m1"]'), bar = el.querySelector('.v6-msg-tools');
      window.__leave = null; window.__gone = null;
      el.addEventListener('mouseleave', () => { window.__leave = performance.now(); window.__gone = null; (function poll() { const c = getComputedStyle(bar); if (c.visibility === 'hidden' || +c.opacity < 0.05) window.__gone = performance.now(); else setTimeout(poll, 8); })(); });
    });
    const b = await box(page, bubble('m1')), c = mid(b);
    await page.mouse.move(c.x, c.y, { steps: 3 }); await wait(page, 100);
    await page.mouse.move(c.x, b.y - 80, { steps: 2 }); await wait(page, 900);
    const ms = await page.evaluate(() => window.__gone - window.__leave);
    assert.ok(ms >= 280 && ms <= 650, `bar was gone ${Math.round(ms)}ms after leaving (want ~300-420)`);
    // second pass: back in within ~150ms
    await page.mouse.move(c.x, c.y, { steps: 3 }); await wait(page, 100);
    await page.mouse.move(c.x, b.y - 80, { steps: 2 }); await wait(page, 120);
    assert.ok(await barOpacity(page, 'm1') > 0.95, 'bar already fading 120ms after leaving');
    await page.mouse.move(c.x, c.y, { steps: 2 }); await wait(page, 700);
    assert.ok(await barOpacity(page, 'm1') > 0.95, 'coming back inside the window did not keep the bar');
    await ctx.close();
  });

  await run('moving to another message: the old bar goes at once, never two toolbars', async () => {
    const { ctx, page } = await open({ width: 1366, height: 768 });
    const a = mid(await box(page, bubble('m1'))); const bb = mid(await box(page, bubble('m2')));
    await page.mouse.move(a.x, a.y, { steps: 3 }); await wait(page, 100);
    assert.deepEqual(await visibleBars(page), ['m1']);
    let most = 0;
    await travel(page, a, { x: bb.x, y: bb.y }, 30, async () => { most = Math.max(most, (await visibleBars(page)).length); });
    await wait(page, 30);
    assert.deepEqual(await visibleBars(page), ['m2'], 'old bar still showing on the new message');
    assert.ok(most <= 1, `${most} toolbars at once on the way`);
    await ctx.close();
  });

  await run('tooltips: no native title on the quote or buttons; quote tip after ~0.5s, above, not over the bar; hidden on the bar; button tip ~0.4s', async () => {
    const { ctx, page } = await open({ width: 1366, height: 768 });
    assert.equal(await page.locator('#list [title]').count(), 0, 'a native title is still on the toolbar/quote');
    for (const el of await page.locator('#list .act-btn').all()) assert.ok(await el.getAttribute('aria-label'), 'a toolbar button lost its aria-label');
    const q = await box(page, '[data-msg-id="m3"] .rq-link'); const qc = mid(q);
    await page.mouse.move(qc.x - 40, qc.y, { steps: 6 });
    const t0 = Date.now(); let seen = null;
    while (Date.now() - t0 < 1500 && !(seen = await tipOn(page))) await wait(page, 15);
    assert.ok(seen, 'quote tooltip never appeared');
    const after = Date.now() - t0; assert.ok(after >= 430 && after <= 900, `quote tooltip after ${after}ms (want ~500)`);
    assert.equal(seen.text, 'Go to the original message');
    await wait(page, 200);
    const tip = (await tipOn(page)).r, tb = await box(page, '[data-msg-id="m3"] .v6-msg-tools');
    assert.ok(tip.bottom <= q.y + 1, `tooltip is not above the quote: ${JSON.stringify(tip)} vs ${JSON.stringify(q)}`);
    assert.ok(tip.right <= tb.x || tb.x + tb.width <= tip.left || tip.bottom <= tb.y || tb.y + tb.height <= tip.top, 'tooltip covers the toolbar');
    const rp = mid(await box(page, replyBtn('m3')));
    await travel(page, { x: qc.x - 40, y: qc.y }, rp, 14);
    assert.equal(await tipOn(page), null, 'quote tooltip still showing over the toolbar');
    const t1 = Date.now(); let b2 = null;
    while (Date.now() - t1 < 1500 && !(b2 = await tipOn(page))) await wait(page, 15);
    assert.ok(b2 && b2.text === 'Reply', 'button tooltip never appeared');
    const after2 = Date.now() - t1; assert.ok(after2 >= 330 && after2 <= 800, `button tooltip after ${after2}ms (want ~400)`);
    assert.ok(b2.r.bottom <= tb.y + 1, 'button tooltip is not above the toolbar');
    await ctx.close();
  });

  await run('dark: button hover is a tint (no zoom), press dips to 94%', async () => {
    const { ctx, page } = await open({ width: 1366, height: 768 }, { dark: true });
    const c = mid(await box(page, bubble('m1'))); await page.mouse.move(c.x, c.y, { steps: 3 }); await wait(page, 80);
    const rp = mid(await box(page, replyBtn('m1'))); await travel(page, c, rp, 12); await wait(page, 200);
    const css = await page.evaluate(sel => { const e = document.querySelector(sel), s = getComputedStyle(e); return { bg: s.backgroundColor, tf: s.transform, tray: getComputedStyle(document.documentElement).getPropertyValue('--tray').trim() }; }, replyBtn('m1'));
    assert.ok(css.tf === 'none' || css.tf === 'matrix(1, 0, 0, 1, 0, 0)', `button zooms on hover: ${css.tf}`);
    assert.notEqual(css.bg, 'rgba(0, 0, 0, 0)', 'hovered button has no background');
    await page.mouse.down(); await wait(page, 200);
    const pressed = await page.evaluate(sel => getComputedStyle(document.querySelector(sel)).transform, replyBtn('m1'));
    assert.ok(/matrix\(0\.9[0-9]*, 0, 0, 0\.9[0-9]*/.test(pressed), `press does not dip: ${pressed}`);
    await page.mouse.up(); await ctx.close();
  });

  await run('phone: layout untouched (tap-driven bar docked above the bubble, 40px buttons, hidden until .m-tools)', async () => {
    const { ctx, page } = await open({ width: 390, height: 844 }, { touch: true });
    assert.deepEqual(await visibleBars(page), [], 'a bar is visible without a tap');
    await page.evaluate(() => document.querySelector('[data-msg-id="m1"]').classList.add('m-tools'));
    await wait(page, 500);
    assert.deepEqual(await visibleBars(page), ['m1'], 'tapped message has no bar ' + JSON.stringify(await page.evaluate(() => { const c = getComputedStyle(document.querySelector('[data-msg-id="m1"] .v6-msg-tools')); return [c.display, c.visibility, c.opacity, c.top, innerWidth, matchMedia('(max-width: 767px)').matches]; })));
    const tb = await box(page, '[data-msg-id="m1"] .v6-msg-tools'), bb = await box(page, bubble('m1')), btn = await box(page, replyBtn('m1'));
    assert.ok(tb.y + tb.height <= bb.y + 2, `bar is not docked above the bubble: ${JSON.stringify(tb)} / ${JSON.stringify(bb)}`);
    near(btn.width, 40, 0.5, 'phone button width');
    await ctx.close();
  });

  await browser.close();
  if (failures.length) { console.log(`\n${failures.length} FAILED`); process.exit(1); }
  console.log('\nall passed');
})().catch(e => { console.error(e); process.exit(1); });
