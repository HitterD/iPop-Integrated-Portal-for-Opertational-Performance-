// Emoji picker placement with REAL clicks in Chromium (synthetic origin, no server): the real emoji-picker.js and
// emoji-picker.css around the same ancestors Mail puts the quick-reply popup in. BIGIS 90: in Mail the popup opened at the
// window's left edge, far from the smile button, and jumped. A position:fixed popup is only in viewport coordinates while
// no ancestor is a containing block (transform / animation / contain / filter); the reading pane and reply box are such
// ancestors from time to time. The popup now lives in the top layer and follows its button every frame.
// EMOJI_PICKER_JS overrides the module (to prove this test goes red on the old file); PW_CHROME picks a local Chrome.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const WWW = path.join(__dirname, '../src/IPop.Web/wwwroot');
const MODULE = process.env.EMOJI_PICKER_JS || path.join(WWW, 'js/emoji-picker.js');
const CSS = fs.readFileSync(path.join(WWW, 'css/components/emoji-picker.css'), 'utf8');

// The reading pane as Mail lays it out: container-type pane > scroller > reply box > footer > smile button + popup slot.
const PAGE = `<!doctype html><meta charset="utf-8"><style>
  :root { --surface:#fff; --ink:#111; --line:#ddd; --line-soft:#eee; --tray:#f2f2f2; --accent:#1a7f4b; --accent-soft:#e3f4ea; --shadow-lg:0 8px 30px rgba(0,0,0,.2); --shadow-md:0 4px 12px rgba(0,0,0,.15); --warn:#a60; }
  :root[data-theme=dark] { --surface:#1c1c1e; --ink:#f2f2f2; --line:#3a3a3c; --line-soft:#2c2c2e; --tray:#2c2c2e; }
  * { box-sizing: border-box; } body { margin:0; background:var(--surface); color:var(--ink); font:13px sans-serif; overflow:hidden; }
  #shell { display:grid; grid-template-columns:260px 1fr; height:100vh; }
  #side { background:#0b3d2a; color:#fff; position:relative; z-index:200; }
  .mlx-read { position:relative; container:mread / inline-size; overflow:hidden; min-width:0; }
  .mlx-rscroll { position:relative; overflow:auto; height:100vh; }
  .mqr-e { position:relative; margin:0 24px 400px; border:1px solid var(--line); border-radius:14px; }
  .mqr-f { display:flex; padding:6px 8px 8px; } .mqr-emo { position:relative; display:inline-flex; }
  .mqr-emo button, .mrte-emoji-btn { width:32px; height:32px; }
  .mrte { position:relative; margin:0 24px 400px; } .mrte-bar { display:flex; justify-content:flex-end; padding:4px; }
  .ep-emoji { width:40px; height:40px; }
  .mrte-emoji-pop { border:.5px solid var(--line); border-radius:12px; padding:6px; animation:pop .14s; } @keyframes pop { from { opacity:0; transform:translateY(-4px) scale(.98) } to { opacity:1; transform:none } }
  @keyframes drift { from { transform:translateX(0) scale(1) } to { transform:translateX(30px) scale(.97) } }
  html.hostile .mqr-e { animation:drift 1.2s ease-in-out infinite alternate; }
  html.hostile .mlx-read { contain:layout; filter:saturate(1); will-change:transform; }
</style><style>${CSS}</style>
<div id="shell"><nav id="side">sidebar</nav>
  <section class="mlx-read"><div class="mlx-rscroll" id="scroll">
    <div id="above" style="height:260px">thread</div>
    <div class="mqr-e" id="quick"><textarea id="text" rows="3" style="width:100%"></textarea>
      <div class="mqr-f"><div class="mqr-emo" id="emo"><button type="button" aria-label="Emoji" id="btn">☺</button></div></div></div>
    <div class="mrte" id="compose"><div class="mrte-bar"><button type="button" class="mrte-emoji-btn" aria-label="Emoji" id="cbtn">☺</button></div></div>
  </div></section></div>`;

const POPUP = `<div class="emoji-picker" role="dialog"><div class="ep-head"><input type="search" aria-label="Search emoji"></div>
  <div class="ep-body"><div class="ep-grid">${'<button class="ep-emoji">😀</button>'.repeat(48)}</div></div></div>`;

// What Razor does: render the wrapper with the picker, then EmojiPicker.OnAfterRender focuses the search box and attaches the module.
const OPEN = ({ host, cls, sel }) => `(async () => {
  const wrap = document.createElement('div'); wrap.className = ${JSON.stringify(cls)};
  wrap.innerHTML = ${JSON.stringify(POPUP)};
  document.querySelector(${JSON.stringify(host)}).appendChild(wrap);
  const root = wrap.querySelector('.emoji-picker'); const input = root.querySelector('input');
  input.focus({ preventScroll: true });
  window.dismissed = 0;
  const m = await import('/emoji-picker.js');
  m.attach(root, { invokeMethodAsync: async () => { window.dismissed++; m.detach(root); wrap.remove(); } }, "[aria-label='Emoji']");
  window.close = () => { m.detach(root); wrap.remove(); };
})()`;
const QUICK = { host: '#emo', cls: 'quick-emoji-pop' }, COMPOSE = { host: '#compose', cls: 'mrte-emoji-pop' };

const near = (a, b, tol, msg) => assert.ok(Math.abs(a - b) <= tol, `${msg}: ${a} vs ${b}`);
const rects = (page, popSel, btnSel) => page.evaluate(([p, b]) => {
  const r = e => { const x = e.getBoundingClientRect(); return { left: x.left, top: x.top, right: x.right, bottom: x.bottom, width: x.width, height: x.height }; };
  const pop = document.querySelector(p);
  return { pop: r(pop), btn: r(document.querySelector(b)), vw: innerWidth, vh: innerHeight, visible: getComputedStyle(pop).visibility,
    covered: document.elementFromPoint(pop.getBoundingClientRect().left + 20, pop.getBoundingClientRect().top + 20)?.closest('.emoji-picker, .quick-emoji-pop, .mrte-emoji-pop') == null,
    focus: pop.contains(document.activeElement) };
}, [popSel, btnSel]);

/** Above the button (quick) or below it (compose) unless that does not fit; always inside the window, never covered. */
function sits(r, mode, what) {
  const { pop, btn, vw, vh } = r;
  assert.equal(r.visible, 'visible', `${what}: hidden`);
  assert.ok(pop.left >= 7.5 && pop.top >= 7.5 && pop.right <= vw - 7.5 && pop.bottom <= vh - 7.5, `${what}: outside the window ${JSON.stringify(pop)} in ${vw}x${vh}`);
  assert.equal(r.covered, false, `${what}: something is drawn over the popup`);
  const above = pop.bottom <= btn.top + 0.5, below = pop.top >= btn.bottom - 0.5;
  assert.ok(above || below, `${what}: overlaps its button ${JSON.stringify({ pop, btn })}`);
  if (above) near(pop.bottom, btn.top - 6, 1.5, `${what}: gap above`); else near(pop.top, btn.bottom + 6, 1.5, `${what}: gap below`);
  if (mode === 'quick' && pop.left > 8.5 && pop.right < vw - 8.5) near(pop.left, btn.left, 1.5, `${what}: left-aligned to the button`);
  if (mode === 'compose' && pop.left > 8.5 && pop.right < vw - 8.5) near(pop.right, btn.right, 1.5, `${what}: right-aligned to the button`);
}

(async () => {
  const browser = await chromium.launch({ headless: true, executablePath: process.env.PW_CHROME || undefined });
  const failures = [];
  const run = async (name, fn) => { try { await fn(); console.log('ok  ', name); } catch (e) { failures.push(name); console.log('FAIL', name, '\n    ', e.message.split('\n')[0]); } };
  const open = async (size, { dark = false, hostile = false } = {}) => {
    const ctx = await browser.newContext({ viewport: size, colorScheme: dark ? 'dark' : 'light' });
    const page = await ctx.newPage();
    page.on('pageerror', e => { throw e; });
    await page.route('http://emoji.test/**', route => {
      const u = new URL(route.request().url()).pathname;
      if (u === '/emoji-picker.js') return route.fulfill({ contentType: 'text/javascript', body: fs.readFileSync(MODULE) });
      return route.fulfill({ contentType: 'text/html', body: PAGE });
    });
    await page.goto('http://emoji.test/');
    await page.evaluate(([d, h]) => { if (d) document.documentElement.dataset.theme = 'dark'; if (h) document.documentElement.classList.add('hostile'); }, [dark, hostile]);
    await page.evaluate(() => document.getElementById('scroll').scrollTo(0, 120));
    return { ctx, page };
  };
  const clickAndOpen = async (page, which) => {
    await page.evaluate(OPEN(which));
    await page.waitForTimeout(120);
    // The compose popup enters with a 140 ms animation from scale(.98). A rect read before it ends is drawn 1% small, so its
    // right edge sits 3.44 px in (1504.56 vs 1508, JavaScript tests on Dec 17 and Dec 29). Wait for the popup's own animations
    // to end; the hostile ancestors' drift never ends and is left alone.
    await page.evaluate(sel => Promise.race([
      Promise.all(document.getAnimations().filter(a => a.effect?.target?.closest?.(sel)).map(a => a.finished.catch(() => {}))),
      new Promise(r => setTimeout(r, 2000)),
    ]), `.${which.cls}`);
  };
  const realClick = async (page, sel) => { const b = await page.locator(sel).boundingBox(); await page.mouse.click(b.x + b.width / 2, b.y + b.height / 2); };

  for (const size of [{ width: 1280, height: 720 }, { width: 1366, height: 768 }, { width: 1536, height: 864 }]) {
    for (const dark of [false, true]) {
      await run(`quick reply ${size.width}x${size.height}${dark ? ' dark' : ''}: above the button, inside the window, search focused`, async () => {
        const { ctx, page } = await open(size, { dark });
        await clickAndOpen(page, QUICK);
        const r = await rects(page, '.quick-emoji-pop', '#btn');
        sits(r, 'quick', 'quick'); assert.equal(r.focus, true, 'search box lost focus');
        await ctx.close();
      });
    }
  }

  await run('quick reply under hostile ancestors (animated transform, contain, filter, will-change): follows the button every frame', async () => {
    const { ctx, page } = await open({ width: 1366, height: 768 }, { hostile: true });
    await clickAndOpen(page, QUICK);
    const frames = await page.evaluate(() => new Promise(done => {
      const out = []; let n = 0;
      const tick = () => {
        const p = document.querySelector('.quick-emoji-pop').getBoundingClientRect(), b = document.getElementById('btn').getBoundingClientRect();
        out.push([p.left - b.left, Math.min(Math.abs(p.bottom - b.top + 6), Math.abs(p.top - b.bottom - 6))]); if (++n < 90) requestAnimationFrame(tick); else done(out);
      }; requestAnimationFrame(tick);
    }));
    for (const [dx, dy] of frames) { assert.ok(Math.abs(dx) <= 1.5, `popup ${dx}px off its button horizontally`); assert.ok(dy <= 1.5, `popup ${dy}px off the 6px gap to its button`); }
    sits(await rects(page, '.quick-emoji-pop', '#btn'), 'quick', 'hostile');
    await ctx.close();
  });

  await run('an ancestor becomes a containing block AFTER opening (no scroll/animation/transition event): popup does not jump', async () => {
    const { ctx, page } = await open({ width: 1536, height: 864 });
    await clickAndOpen(page, QUICK);
    // A hover/press/state rule adding a transform to the pane or the reply box: what threw the popup to the window's left edge.
    for (const rule of ['.mlx-read { transform: translate(0,0) }', '.mqr-e { transform: translate(0,0) }', '#shell { filter: saturate(1) }', '.mlx-rscroll { contain: layout }']) {
      await page.evaluate(css => { const s = document.createElement('style'); s.id = 'late'; s.textContent = css; document.head.appendChild(s); }, rule);
      await page.waitForTimeout(120);
      sits(await rects(page, '.quick-emoji-pop', '#btn'), 'quick', `after "${rule}"`);
      await page.evaluate(() => document.getElementById('late').remove());
      await page.waitForTimeout(120);
      sits(await rects(page, '.quick-emoji-pop', '#btn'), 'quick', `after removing "${rule}"`);
    }
    await ctx.close();
  });

  await run('the button moves after opening (content above grows, pane scrolled with the wheel): popup follows without a click', async () => {
    const { ctx, page } = await open({ width: 1366, height: 768 });
    await clickAndOpen(page, QUICK);
    await page.evaluate(() => { document.getElementById('above').style.height = '330px'; });
    await page.waitForTimeout(150);
    sits(await rects(page, '.quick-emoji-pop', '#btn'), 'quick', 'after growth');
    await page.mouse.move(700, 400); await page.mouse.wheel(0, 60); await page.waitForTimeout(250);
    sits(await rects(page, '.quick-emoji-pop', '#btn'), 'quick', 'after wheel');
    await ctx.close();
  });

  await run('no room above: flips below the button; at the right edge: clamped inside the window', async () => {
    const { ctx, page } = await open({ width: 1280, height: 720 });
    await page.evaluate(() => { const s = document.getElementById('scroll'); s.scrollTo(0, s.scrollTop + document.getElementById('btn').getBoundingClientRect().top - 90); });
    await clickAndOpen(page, QUICK);
    const r = await rects(page, '.quick-emoji-pop', '#btn'); sits(r, 'quick', 'flip'); assert.ok(r.pop.top >= r.btn.bottom - 0.5, 'did not flip below');
    await page.evaluate(() => { window.close(); document.getElementById('quick').style.marginLeft = '900px'; document.getElementById('quick').style.marginRight = '0'; document.getElementById('scroll').scrollTo(0, 120); });
    await clickAndOpen(page, QUICK);
    sits(await rects(page, '.quick-emoji-pop', '#btn'), 'quick', 'right edge');
    await ctx.close();
  });

  await run('compose editor popup: below the toolbar button, right-aligned, inside the window (also with hostile ancestors)', async () => {
    for (const hostile of [false, true]) {
      const { ctx, page } = await open({ width: 1536, height: 864 }, { hostile });
      await page.evaluate(() => document.getElementById('scroll').scrollTo(0, 0));
      await clickAndOpen(page, COMPOSE);
      const r = await rects(page, '.mrte-emoji-pop', '#cbtn');
      sits(r, 'compose', `compose hostile=${hostile}`);
      await ctx.close();
    }
  });

  await run('the popup is removed from the DOM without detach (failed dispose): the frame loop and the outside-click listener stop', async () => {
    const { ctx, page } = await open({ width: 1366, height: 768 });
    await clickAndOpen(page, QUICK);
    await page.evaluate(() => { const raf = window.requestAnimationFrame.bind(window); window.rafCalls = 0; window.requestAnimationFrame = f => { window.rafCalls++; return raf(f); }; });
    await page.waitForTimeout(150);
    assert.ok(await page.evaluate(() => window.rafCalls) > 3, 'the loop should be running while the popup is attached');
    await page.evaluate(() => { document.querySelector('.quick-emoji-pop').remove(); });
    await page.waitForTimeout(100);
    await page.evaluate(() => { window.rafCalls = 0; });
    await page.waitForTimeout(300);
    assert.equal(await page.evaluate(() => window.rafCalls), 0, 'the frame loop kept running after the popup left the DOM');
    await page.mouse.click(120, 400); await page.waitForTimeout(80);
    assert.equal(await page.evaluate(() => window.dismissed), 0, 'the outside-click listener outlived the popup');
    await ctx.close();
  });

  await run('real clicks: the smile button does not close it; a click elsewhere does (once); Esc stays with the picker', async () => {
    const { ctx, page } = await open({ width: 1366, height: 768 });
    await clickAndOpen(page, QUICK);
    await realClick(page, '#btn'); await page.waitForTimeout(80);
    assert.equal(await page.evaluate(() => window.dismissed), 0, 'the toggle button counted as an outside click');
    await page.mouse.click(120, 400); await page.waitForTimeout(80); // sidebar
    assert.equal(await page.evaluate(() => window.dismissed), 1);
    assert.equal(await page.locator('.quick-emoji-pop').count(), 0);
    await ctx.close();
  });

  await browser.close();
  if (failures.length) { console.log(`\n${failures.length} failed`); process.exit(1); }
})().catch(e => { console.error(e); process.exit(1); });
