// Presence "On leave" in Chat, in real Chromium (item 232, approved mockup calendar-custom-types 3C): the ring dot in the room list, the soft
// pill and "On leave · back Mon 21 Dec" status line in the DM header, the quiet strip at the end of the thread, the Group info member row and
// the full pill (contact info, People). The markup is the REAL Blazor output (tests/fixtures/chat-leave.html, kept honest by
// ChatLeaveFixtureTests; the message rows are tests/fixtures/chat-runs-dm.html) wrapped in the real stylesheets in index.html's order.
// Checked in light, dark and Christmas at 820 and 390 px: ring dot differs from on/away/busy/off, text contrast >= 4.5, nothing overflows
// sideways, the strip comes after the last message, and no message row carries any leave markup (scrolling does no new per-message work).
// CHAT_LEAVE_SHOTS=<dir> also writes screenshots. CHAT_LEAVE_WWW points at another wwwroot, PW_CHROME at a local Chrome.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const WWW = path.resolve(process.env.CHAT_LEAVE_WWW || path.join(__dirname, '../src/IPop.Web/wwwroot'));
const FIX = path.join(__dirname, 'fixtures');
const INDEX = fs.readFileSync(path.join(WWW, 'index.html'), 'utf8');
const SHEETS = [...INDEX.matchAll(/<link rel="stylesheet" href="(css\/[^"?]+)(\?v=[^"]*)?"/g)].map(m => m[1]);
const leave = fs.readFileSync(path.join(FIX, 'chat-leave.html'), 'utf8').trim();
const dmRows = fs.readFileSync(path.join(FIX, 'chat-runs-dm.html'), 'utf8');
const SHOTS = process.env.CHAT_LEAVE_SHOTS;

// One case of the golden fixture by its data-case name.
const part = (name) => { const m = leave.match(new RegExp(`<div data-case="${name}">([\\s\\S]*?)</div>(?=<div data-case=|$)`)); assert.ok(m, `fixture case ${name}`); return m[1]; };

const dot = (cls, bg) => `<div class="room-av-wrap"><div class="room-av person-av" style="background:${bg}">RS</div><span class="presence-dot ${cls}"></span></div>`;
const roomRow = (cls, name, prev, active) => `<div class="room-item ${active ? 'active' : ''}">${dot(cls, '#1c7ed6')}<div class="room-info"><div class="room-row-top"><span class="room-name">${name}</span><span class="room-time">09:12</span></div><div class="room-row-sub"><span class="room-preview">${prev}</span></div></div></div>`;

const page_ = (body, { dark, xmas }) => `<!doctype html><html data-theme="${dark ? 'dark' : 'light'}" class="${xmas ? 'theme-xmas' : ''}"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">${SHEETS.map(h => `<link rel="stylesheet" href="/${h}">`).join('')}
<style>[data-fixture-image]{width:258px;height:172px;background:#9aa}</style></head><body><div id="app">${body}</div><script src="/js/lucide.min.js"></script><script>lucide.createIcons();</script></body></html>`;

const screen = ({ cls, lead }) => `<div class="chat-area m-detail" style="height:100vh;display:flex">
  <div class="room-pane" style="width:300px;flex:none"><div class="room-list">${roomRow('leave', 'Rina Safitri', 'Thanks! Enjoy your leave.', true)}${roomRow('on', 'Budi Hartono', 'See you at 14:00')}${roomRow('away', 'Citra Dewi', 'Ok noted')}${roomRow('busy', 'Dimas P.', 'In a meeting')}${roomRow('off', 'ICT Team', 'Patch window moved')}</div></div>
  <div class="conv-pane" style="flex:1;min-width:0"><div class="conv-header"><button type="button" class="header-avatar-btn person-av" style="background:#1c7ed6">RS</button>
    <div class="header-info"><div class="header-name-row"><span class="header-name">${cls.name}</span>${part('header-pill-' + cls.tag)}</div><div class="header-status-line">${part('status-line-' + cls.tag)}</div></div></div>
    <div class="conv-body-flex"><div class="conv-chat-flow"><div class="messages" id="list">${dmRows}${part('strip-' + cls.tag)}</div></div></div></div></div>
  <div id="extras" style="position:fixed;right:0;bottom:0;width:360px;background:var(--surface);padding:12px"><div class="m-chat-gh">${part('pill-full-' + cls.tag)}</div><div class="member-list">${part('member-' + cls.tag)}${part('member-on')}</div>
  <div class="room-person nc-row"><div class="nc-info"><div class="nc-name">Rina Safitri</div><div class="nc-pos">Finance</div>${part('pill-full-' + cls.tag)}</div></div></div></div>`;

// WCAG contrast. Chromium may report color-mix() as color(srgb r g b) in 0..1.
const rgb = (c) => { const n = c.match(/-?[\d.]+/g).map(Number); return c.startsWith('color(') ? n.slice(0, 3).map(v => v * 255) : n.slice(0, 3); };
const lin = (v) => { v /= 255; return v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; };
const lum = ([r, g, b]) => 0.2126 * lin(r) + 0.7152 * lin(g) + 0.0722 * lin(b);
const contrast = (fg, bg) => { const [x, y] = [lum(rgb(fg)), lum(rgb(bg))].sort((p, q) => q - p); return (x + 0.05) / (y + 0.05); };

const assertDots = (dots) => {
  assert.equal(dots.leave.w, 11);
  assert.match(dots.leave.shadow, /inset/);
  for (const o of ['on', 'away', 'busy', 'off']) assert.notEqual(dots.leave.shadow + dots.leave.bg, dots[o].shadow + dots[o].bg, `leave dot differs from ${o}`);
};

(async () => {
  const browser = await chromium.launch({ headless: true, executablePath: process.env.PW_CHROME || undefined });
  const failures = [];
  const run = async (name, fn) => { try { await fn(); console.log('ok  ', name); } catch (e) { failures.push(name); console.log('FAIL', name, '\n    ', e.message.split('\n').slice(0, 4).join(' | ')); } };
  const open = async (html, size, opts) => {
    const ctx = await browser.newContext({ viewport: size, colorScheme: opts.dark ? 'dark' : 'light', ...(size.width < 500 ? { hasTouch: true, isMobile: true } : {}) });
    const page = await ctx.newPage();
    page.on('pageerror', e => { throw e; });
    await page.route('http://chat.test/**', route => {
      const u = decodeURIComponent(new URL(route.request().url()).pathname);
      const file = path.join(WWW, u);
      if (u === '/') return route.fulfill({ contentType: 'text/html', body: page_(html, opts) });
      if (file.startsWith(WWW) && fs.existsSync(file) && fs.statSync(file).isFile())
        return route.fulfill({ contentType: /\.css$/.test(u) ? 'text/css' : /\.js$/.test(u) ? 'text/javascript' : /\.svg$/.test(u) ? 'image/svg+xml' : 'application/octet-stream', body: fs.readFileSync(file) });
      return route.fulfill({ status: 404, body: '' });
    });
    await page.goto('http://chat.test/');
    if (opts.messages !== false) await page.waitForFunction(() => document.querySelectorAll('#list [data-msg-id]').length > 0);
    await page.evaluate(() => document.fonts.ready);
    return { ctx, page };
  };

  for (const dark of [false, true]) for (const xmas of [false, true]) for (const width of [820, 390]) for (const tag of ['date', 'nodate']) {
    const label = `${dark ? 'dark' : 'light'}${xmas ? '+xmas' : ''} ${width}px ${tag}`;
    const opts = { dark, xmas };
    await run(`on leave: dot, pill, status line, strip, member row (${label})`, async () => {
      const { ctx, page } = await open(screen({ cls: { name: 'Rina Safitri', tag } }), { width, height: 900 }, opts);
      const m = await page.evaluate(() => {
        const cs = (el) => getComputedStyle(el), r = (el) => el.getBoundingClientRect();
        const dots = Object.fromEntries([...document.querySelectorAll('.room-item .presence-dot')].map(d => [d.classList[1], { bg: cs(d).backgroundColor, shadow: cs(d).boxShadow, w: r(d).width }]));
        const surface = cs(document.querySelector('.room-pane')).getPropertyValue('--surface') || '';
        const pillEl = document.querySelector('.header-name-row .leave-pill'), pill = pillEl && { fg: cs(pillEl).color, bg: cs(pillEl).backgroundColor, h: r(pillEl).height, right: r(pillEl).right, svg: !!pillEl.querySelector('svg'), icon: pillEl.querySelector('svg') && r(pillEl.querySelector('svg')).width };
        const info = document.querySelector('.header-info'), line = document.querySelector('.header-status-line');
        const strip = document.querySelector('.lv-strip'), rows = [...document.querySelectorAll('#list [data-msg-id]')], last = rows[rows.length - 1], list = document.querySelector('#list');
        const full = document.querySelector('#extras .leave-pill');
        const mem = [...document.querySelectorAll('#extras .grp-member .role')].map(e => ({ text: e.textContent, over: e.scrollWidth > e.clientWidth }));
        return {
          dots, surface, pill, infoRight: r(info).right, lineH: r(line).height, lineOver: line.scrollWidth > line.clientWidth,
          strip: strip && { fg: cs(strip).color, bg: cs(strip).backgroundColor, bFg: cs(strip.querySelector('b')).color, top: r(strip).top, left: r(strip).left, right: r(strip).right, text: strip.textContent },
          lastBottom: r(last).bottom, listRight: r(list).right, listScrollW: list.scrollWidth, listClientW: list.clientWidth,
          full: full && { text: full.textContent, over: full.scrollWidth > full.clientWidth, right: r(full).right },
          mem, perMessage: document.querySelectorAll('#list [data-msg-id] .leave-pill, #list [data-msg-id] .lv-strip, #list [data-msg-id] .presence-dot').length,
          docOverflowX: document.documentElement.scrollWidth > window.innerWidth + 1,
        };
      });
      // Ring dot (the phone shows the room list and the conversation one at a time: checked in its own page below).
      if (width >= 500) assertDots(m.dots);
      // Header pill and status line.
      assert.ok(m.pill && m.pill.svg && m.pill.icon >= 12, 'header pill with the palm icon');
      assert.ok(contrast(m.pill.fg, m.pill.bg) >= 4.5, `pill contrast ${contrast(m.pill.fg, m.pill.bg).toFixed(2)}`);
      assert.ok(m.pill.right <= m.infoRight + 1, 'pill stays inside the header');
      assert.ok(m.lineH < 24, 'status line is one line');
      // Strip at the end of the thread.
      assert.ok(m.strip.top >= m.lastBottom - 1, 'strip comes after the last message');
      assert.ok(contrast(m.strip.fg, m.strip.bg) >= 4.5, `strip text contrast ${contrast(m.strip.fg, m.strip.bg).toFixed(2)}`);
      assert.ok(contrast(m.strip.bFg, m.strip.bg) >= 4.5, 'strip bold contrast');
      assert.ok(m.strip.right <= m.listRight + 1 && m.listScrollW <= m.listClientW + 1, 'strip does not overflow sideways');
      assert.equal(/back /.test(m.strip.text), tag === 'date');
      // Full pill and the member row.
      assert.equal(m.full.text.trim(), tag === 'date' ? 'On leave · back Mon 21 Dec' : 'On leave');
      assert.ok(m.full.right <= width + 1);
      assert.equal(m.mem[0].text, tag === 'date' ? 'On leave · back Mon 21 Dec · Finance' : 'On leave · Finance');
      assert.equal(m.mem[1].text, 'Online · Finance');
      assert.equal(m.perMessage, 0, 'no leave markup inside any message row');
      assert.equal(m.docOverflowX, false, 'no sideways page scroll');
      if (SHOTS && tag === 'date') {
        fs.mkdirSync(SHOTS, { recursive: true });
        const base = path.join(SHOTS, `chat-on-leave-${dark ? 'dark' : 'light'}${xmas ? '-xmas' : ''}-${width}`);
        await page.evaluate(() => { document.querySelector('#extras').style.display = 'none'; const l = document.querySelector('#list'); l.scrollTop = l.scrollHeight; });
        await page.screenshot({ path: base + '.png' });
        await page.evaluate(() => { document.querySelector('#extras').style.cssText = 'display:block;width:340px;padding:12px;background:var(--surface)'; document.querySelector('.chat-area').style.display = 'none'; });
        await page.locator('#extras').screenshot({ path: base + '-extras.png' });
      }
      await ctx.close();
    });
  }

  for (const dark of [false, true]) for (const xmas of [false, true]) await run(`phone room list: the ring dot differs from on/away/busy/off (${dark ? 'dark' : 'light'}${xmas ? '+xmas' : ''} 390px)`, async () => {
    const list = ['leave', 'on', 'away', 'busy', 'off'].map((c, i) => roomRow(c, 'Person ' + i, 'preview', c === 'leave')).join('');
    const { ctx, page } = await open(`<div class="chat-area" style="height:100vh"><div class="room-pane"><div class="room-list">${list}</div></div></div>`, { width: 390, height: 700 }, { dark, xmas, messages: false });
    const dots = await page.evaluate(() => Object.fromEntries([...document.querySelectorAll('.room-item .presence-dot')].map(d => [d.classList[1], { bg: getComputedStyle(d).backgroundColor, shadow: getComputedStyle(d).boxShadow, w: d.getBoundingClientRect().width }])));
    assertDots(dots);
    if (SHOTS && !xmas) { fs.mkdirSync(SHOTS, { recursive: true }); await page.screenshot({ path: path.join(SHOTS, `chat-on-leave-list-${dark ? 'dark' : 'light'}-390.png`) }); }
    await ctx.close();
  });

  await run('a partner who is not on leave shows no pill, no strip and no leave dot', async () => {
    const { ctx, page } = await open(`<div class="chat-area"><div class="messages" id="list">${dmRows}${part('strip-none')}</div><div class="header-name-row">${part('header-pill-none')}</div></div>`, { width: 820, height: 600 }, {});
    assert.equal(await page.locator('.leave-pill, .lv-strip, .presence-dot.leave').count(), 0);
    await ctx.close();
  });

  await browser.close();
  if (failures.length) { console.log(`\n${failures.length} failed`); process.exit(1); }
  console.log('\nall passed');
})();
