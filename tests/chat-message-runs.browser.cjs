// WhatsApp-style message runs in the chat list, in real Chromium (chat people grouping part B, approved mockup b-message-runs).
// The markup is the REAL Blazor output (tests/fixtures/chat-runs-{group,dm,thread}.html, kept honest by ChatRunsFixtureTests) wrapped in the real
// stylesheets in index.html's order, so the break rules (other sender, >= 10 min, new day, system row) are checked as rendered, and the
// look (photo top-left on the first bubble only, name inside it, 2px inside a run, 10px between runs, 12 name colours) as laid out.
// CHAT_RUNS_WWW points at another wwwroot (e.g. a checkout of main), CHAT_RUNS_FIXTURE_DIR at another fixture dir, PW_CHROME at a local Chrome.
// CHAT_RUNS_PERF_ONLY=1 skips the layout cases. CHAT_RUNS_PERF=1 also scrolls a ~200-row list (CHAT_RUNS_COPIES x 17; a chat window is about 200 rows) with the real mouse wheel and prints frame times (numbers only, never an assertion).
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const WWW = path.resolve(process.env.CHAT_RUNS_WWW || path.join(__dirname, '../src/IPop.Web/wwwroot'));
const FIX = path.resolve(process.env.CHAT_RUNS_FIXTURE_DIR || path.join(__dirname, 'fixtures'));
const INDEX = fs.readFileSync(path.join(WWW, 'index.html'), 'utf8');
const SHEETS = [...INDEX.matchAll(/<link rel="stylesheet" href="(css\/[^"?]+)(\?v=[^"]*)?"/g)].map(m => m[1]);
const fixture = (kind) => fs.readFileSync(path.join(FIX, `chat-runs-${kind}.html`), 'utf8');

const page_ = (inner, { dark, xmas, raw }) => `<!doctype html><html data-theme="${dark ? 'dark' : 'light'}" class="${xmas ? 'theme-xmas' : ''}"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">${SHEETS.map(h => `<link rel="stylesheet" href="/${h}">`).join('')}
<style>[data-fixture-image]{width:258px;height:172px;background:linear-gradient(160deg,#cfd8c9,#6f7f6a 60%,#55604f)}</style></head>
<body><div id="app">${raw !== undefined ? raw : `<div class="chat-area m-detail" style="height:100vh"><div class="room-pane"></div><div class="conv-pane"><div class="conv-body-flex"><div class="conv-chat-flow"><div class="messages" id="list">${inner}</div></div></div></div></div>`}</div></body></html>`;

// Message number (1-based, DOM order of [data-msg-id]) -> does it open a run? and why. Recv rows only; own and system rows never show a head.
const GROUP_HEADS = { 1: 'first message', 4: 'other sender', 8: 'other sender', 9: '13 min gap', 10: 'new day', 13: 'after a system row', 15: 'other sender', 16: 'other sender (jumbo emoji)' };
const GROUP_CONTINUES = { 2: 1, 3: 1, 5: 4, 11: 10, 14: 13, 17: 16 };   // continuation -> the message whose run it joins (5 is 8 min after 4)
const OWN = [6, 7], SYSTEM = [12];

const rows = (page) => page.evaluate(() => [...document.querySelectorAll('#list [data-msg-id]')].map((el, i) => {
  const r = el.getBoundingClientRect(), b = el.querySelector('.bubble'), br = b && b.getBoundingClientRect();
  const av = el.querySelector('.msg-avatar'), ar = av && av.getBoundingClientRect(), nm = el.querySelector('.b-name'), nr = nm && nm.getBoundingClientRect();
  return { n: i + 1, cls: el.className, top: r.top, bottom: r.bottom, left: r.left,
    bubble: br && { bgUnder: [255, 255, 255], x: br.x, y: br.y, w: br.width, h: br.height, r: br.right, b: br.bottom, bg: getComputedStyle(b).backgroundColor, pad: getComputedStyle(b).paddingTop, cls: b.className },
    avatar: ar && { x: ar.x, y: ar.y, w: ar.width, h: ar.height }, avatarEls: el.querySelectorAll('.msg-avatar, .avatar, .avatar-btn').length,
    name: nr && { x: nr.x, y: nr.y, r: nr.right, b: nr.bottom, color: getComputedStyle(nm).color, cls: nm.className, text: nm.textContent, fs: getComputedStyle(nm).fontSize, fw: getComputedStyle(nm).fontWeight },
    heads: el.querySelectorAll('.b-head').length,
    titles: el.querySelectorAll('.b-title').length,
    title: (() => { const t = el.querySelector('.b-title'); if (!t) return null; const q = t.getBoundingClientRect(), s = getComputedStyle(t); return { text: t.textContent, x: q.x, y: q.y, r: q.right, b: q.bottom, h: q.height, w: q.width, color: s.color, fs: s.fontSize, ws: s.whiteSpace, to: s.textOverflow, ov: s.overflow, over: t.scrollWidth > t.clientWidth, inFrame: !!t.closest('.media-framed') }; })() };
}));
// WCAG 2.x contrast of two computed css colours; an alpha < 1 is composited over `under`.
const rgb = (c) => c.match(/[\d.]+/g).map(Number);
const over = (fg, bg) => { const a = fg.length > 3 ? fg[3] : 1; return [0, 1, 2].map(i => fg[i] * a + bg[i] * (1 - a)); };
const lin = (v) => { v /= 255; return v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; };
const lum = ([r, g, b]) => 0.2126 * lin(r) + 0.7152 * lin(g) + 0.0722 * lin(b);
const contrast = (fg, bg, under = [255, 255, 255]) => { const b_ = over(rgb(bg), under), f = over(rgb(fg), b_), [x, y] = [lum(f), lum(b_)].sort((p, q) => q - p); return (x + 0.05) / (y + 0.05); };
const near = (a, b, tol, msg) => assert.ok(Math.abs(a - b) <= tol, `${msg}: ${a} vs ${b} (tol ${tol})`);

(async () => {
  const browser = await chromium.launch({ headless: true, executablePath: process.env.PW_CHROME || undefined });
  const failures = [];
  const run = async (name, fn) => { try { await fn(); console.log('ok  ', name); } catch (e) { failures.push(name); console.log('FAIL', name, '\n    ', e.message.split('\n').slice(0,4).join(' | ')); } };
  const open = async (html, size, opts = {}) => {
    const ctx = await browser.newContext({ viewport: size, colorScheme: opts.dark ? 'dark' : 'light', ...(size.width < 500 ? { hasTouch: true, isMobile: true } : {}) });
    const page = await ctx.newPage();
    page.on('pageerror', e => { throw e; });
    await page.route('http://chat.test/**', route => {
      const u = decodeURIComponent(new URL(route.request().url()).pathname);
      const file = path.join(WWW, u);
      if (u === '/') return route.fulfill({ contentType: 'text/html', body: page_(html, opts) });
      if (file.startsWith(WWW) && fs.existsSync(file) && fs.statSync(file).isFile())
        return route.fulfill({ contentType: /\.css$/.test(u) ? 'text/css' : /\.svg$/.test(u) ? 'image/svg+xml' : 'application/octet-stream', body: fs.readFileSync(file) });
      return route.fulfill({ status: 404, body: '' });
    });
    await page.goto('http://chat.test/');
    await page.waitForFunction((raw) => raw || document.querySelectorAll('#list [data-msg-id]').length > 0, opts.raw !== undefined);
    await page.evaluate(() => document.fonts.ready);
    return { ctx, page };
  };

  if (process.env.CHAT_RUNS_PERF_ONLY !== '1') for (const dark of [false, true]) for (const xmas of [false, true]) for (const width of [820, 390]) {
    const tag = `${dark ? 'dark' : 'light'}${xmas ? '+xmas' : ''} ${width}px`;
    const opts = { dark, xmas };

    await run(`group: a run opens only on the right messages, with photo and name (${tag})`, async () => {
      const { ctx, page } = await open(fixture('group'), { width, height: 2400 }, opts);
      const r = await rows(page);
      assert.equal(r.length, 17);
      for (const n of Object.keys(GROUP_HEADS).map(Number)) {
        const m = r[n - 1];
        assert.equal(m.heads, 1, `message ${n} (${GROUP_HEADS[n]}) should open a run with a name`);
        assert.equal(m.avatarEls, 1, `message ${n} should carry exactly one photo`);
      }
      for (const n of Object.keys(GROUP_CONTINUES).map(Number)) {
        assert.equal(r[n - 1].heads, 0, `message ${n} continues a run: no name`);
        assert.equal(r[n - 1].avatarEls, 0, `message ${n} continues a run: no photo element at all (not just hidden)`);
        assert.ok(!r[n - 1].cls.includes('msg-avatar'), 'no avatar class on the row');
      }
      for (const n of [...OWN, ...SYSTEM]) { assert.equal(r[n - 1].heads, 0, `message ${n}: own/system rows never show a name`); assert.equal(r[n - 1].avatarEls, 0, `message ${n}: no photo`); }
      await ctx.close();
    });

    await run(`group: photo top-left of the first bubble, name inside it, photo column kept for continuations (${tag})`, async () => {
      const { ctx, page } = await open(fixture('group'), { width, height: 2400 }, opts);
      const r = await rows(page);
      for (const n of Object.keys(GROUP_HEADS).map(Number)) {
        const m = r[n - 1];
        assert.equal(m.avatar.w, 28); assert.equal(m.avatar.h, 28);
        near(m.avatar.y, n === 16 ? m.name.y - 1 : m.bubble.y, 1.5, `message ${n}: photo is top-aligned with its bubble (the jumbo emoji's name chip)`);
        assert.ok(m.avatar.x + m.avatar.w <= m.bubble.x + 0.5, `message ${n}: photo sits left of the bubble`);
        if (n !== 16) {   // the jumbo emoji has no bubble to hold the name: it sits above the emoji on a chip
          assert.ok(m.name.x >= m.bubble.x - 0.5 && m.name.r <= m.bubble.r + 0.5 && m.name.y >= m.bubble.y - 0.5 && m.name.b <= m.bubble.b + 0.5, `message ${n}: name inside the bubble`);
        }
        near(m.name.b - m.name.y, 16, 2.5, `message ${n}: name line height`);
        assert.equal(m.name.fs, '12.5px'); assert.equal(m.name.fw, '650');
      }
      for (const [cn, hn] of Object.entries(GROUP_CONTINUES)) {
        const c = r[cn - 1], h = r[hn - 1];
        if (Number(hn) === 16) continue;
        near(c.bubble.x, h.bubble.x, 1, `message ${cn}: bubble lines up with the first bubble of its run (photo column kept)`);
      }
      await ctx.close();
    });

    await run(`group: 2px inside a run, 10px between runs, own messages tight too (${tag})`, async () => {
      const { ctx, page } = await open(fixture('group'), { width, height: 2400 }, opts);
      const r = await rows(page);
      const gap = (a, b) => r[b - 1].top - r[a - 1].bottom;
      for (const [a, b] of [[1, 2], [2, 3], [4, 5], [6, 7], [10, 11], [13, 14], [16, 17]]) near(gap(a, b), 2, 0.6, `gap ${a}->${b} inside a run`);
      for (const [a, b] of [[3, 4], [5, 6], [7, 8], [8, 9], [14, 15], [15, 16]]) near(gap(a, b), 10, 1.5, `gap ${a}->${b} between runs`);
      await ctx.close();
    });

    await run(`group: one colour per person, 12 slots, readable (${tag})`, async () => {
      const { ctx, page } = await open(fixture('group'), { width, height: 2400 }, opts);
      const r = await rows(page);
      const colour = (n) => r[n - 1].name.color;
      for (const n of [4, 8, 9, 10, 15]) assert.equal(r[n - 1].name.cls.includes('nm-'), true);
      assert.equal(colour(1), colour(8)); assert.equal(colour(1), colour(9)); assert.equal(colour(1), colour(10)); assert.equal(colour(1), colour(15));   // Rina, every time
      assert.notEqual(colour(1), colour(4)); assert.notEqual(colour(1), colour(13)); assert.notEqual(colour(4), colour(13));                              // three people, three colours
      const slots = await page.evaluate(() => Array.from({ length: 12 }, (_, i) => getComputedStyle(document.documentElement).getPropertyValue(`--nm-${i}`).trim()));
      assert.equal(new Set(slots).size, 12); assert.ok(slots.every(Boolean));
      await ctx.close();
    });

    await run(`group: a picture that opens a run gets the thin frame, the name sits in it; a continuation picture has none (${tag})`, async () => {
      const { ctx, page } = await open(fixture('group'), { width, height: 2400 }, opts);
      const r = await rows(page);
      const open_ = r[12], cont = r[2];   // 13 opens (after the system row), 3 continues
      assert.ok(open_.bubble.cls.includes('media-framed')); assert.equal(open_.bubble.pad, '5px');
      assert.ok(!cont.bubble.cls.includes('media-framed')); assert.equal(cont.bubble.pad, '0px');
      assert.ok(open_.name.y >= open_.bubble.y && open_.name.b <= open_.bubble.b);
      const bg = open_.bubble.bg;
      assert.equal(bg, r[13].bubble.bg, 'the frame is the bubble colour of the text bubble under it');
      await ctx.close();
    });

    await run(`group: reply quote keeps the name above it; no sideways scroll (${tag})`, async () => {
      const { ctx, page } = await open(fixture('group'), { width, height: 2400 }, opts);
      const r = await rows(page);
      const q = await page.evaluate(() => [...document.querySelectorAll('#list .reply-quote')].map(e => e.getBoundingClientRect().y));
      assert.ok(q.length === 2); assert.ok(r[3].name.b <= q[0] + 0.5, 'name above the quote (message 4)'); assert.ok(r[14].name.b <= q[1] + 0.5, 'name above the quote (message 15)');
      const o = await page.evaluate(() => { const l = document.querySelector('#list'); return [l.scrollWidth, l.clientWidth, document.documentElement.scrollWidth, innerWidth]; });
      assert.ok(o[0] <= o[1] + 1 && o[2] <= o[3] + 1, `horizontal overflow ${o}`);
      assert.ok(r.every(m => !m.bubble || m.bubble.r <= width + 0.5), 'every bubble stays on screen');
      await ctx.close();
    });

    await run(`thread: a reply's photo stays at the bottom of its reply, in a first row and in a continuation row (${tag})`, async () => {
      const { ctx, page } = await open(fixture('thread'), { width, height: 2400 }, opts);
      const measure = () => page.evaluate(() => [...document.querySelectorAll('#list .thread-reply')].map(el => {
        const a = el.querySelector('.msg-avatar').getBoundingClientRect(), b = el.querySelector('.bubble-wrap').getBoundingClientRect(), s = getComputedStyle(el.querySelector('.msg-avatar'));
        return { aTop: a.top, aBottom: a.bottom, bTop: b.top, bBottom: b.bottom, alignSelf: s.alignSelf, w: a.width, h: a.height, hidden: s.visibility };
      }));
      const check = (m, where) => {
        assert.equal(m.length, 2, `${where}: two replies`);
        const [long, short] = m;
        assert.ok(long.bBottom - long.bTop > 2 * long.h, `${where}: the long reply is much taller than its photo (so top and bottom differ)`);
        near(long.aBottom, long.bBottom, 1.5, `${where}: photo bottom meets the reply's bottom (not top-aligned like a run photo)`);
        assert.ok(long.aTop - long.bTop > 10, `${where}: photo is not at the top of a tall reply`);
        assert.ok(/end/.test(long.alignSelf) && /end/.test(short.alignSelf), 'align-self ' + long.alignSelf + ' / ' + short.alignSelf);
        assert.equal(long.w, 20); assert.equal(long.h, 20); assert.equal(long.hidden, 'visible');
      };
      check(await measure(), 'thread under the first message of a run');
      // The same panel under a continuation row (.grouped): its photos must not vanish or move either.
      await page.evaluate(() => { const rows = document.querySelectorAll('#list [data-msg-id]'); rows[1].appendChild(rows[0].querySelector('.thread-replies')); });
      assert.ok(await page.evaluate(() => document.querySelectorAll('#list [data-msg-id]')[1].classList.contains('grouped')), 'row 2 is a continuation');
      check(await measure(), 'thread under a continuation row');
      await ctx.close();
    });

    // ---- Task C: the line under the name ("Position · Department"; Department only for a normal user, Position only reaches an Admin) ----
    const TITLE_RUN_HEADS = { 1: 0, 8: 0, 9: 0, 10: 0, 13: 1, 15: 0 };   // message -> 0 = Rina, 1 = Hendra (13 is Hendra's picture)
    const titleCase = (admin) => async () => {
      const { ctx, page } = await open(fixture(admin ? 'group-admin' : 'group'), { width, height: 2400 }, opts);
      const r = await rows(page);
      const want = admin ? ['Supervisor · Production', 'Asst. Manager 1 · ICT'] : ['Production', 'ICT'];
      for (const [n, who] of Object.entries(TITLE_RUN_HEADS)) {
        const m = r[n - 1];
        assert.equal(m.titles, 1, `message ${n}: first bubble of a run carries the line`);
        assert.equal(m.title.text, want[who], `message ${n}: text`);
        assert.ok(m.title.y >= m.name.b - 1 && m.title.y - m.name.b <= 6, `message ${n}: line sits right under the name (${m.title.y} vs ${m.name.b})`);
        assert.ok(m.title.x >= m.bubble.x - 0.5 && m.title.r <= m.bubble.r + 0.5 && m.title.b <= m.bubble.b + 0.5, `message ${n}: line inside the bubble`);
        assert.equal(m.title.fs, '11px'); assert.equal(m.title.ws, 'nowrap'); assert.equal(m.title.to, 'ellipsis'); assert.equal(m.title.ov, 'hidden');
        assert.ok(m.title.h <= 15.5, `message ${n}: one line (${m.title.h}px)`);
        assert.ok(contrast(m.title.color, m.bubble.bg, r[n - 1].bubble.bgUnder) >= 4.5, `message ${n}: ${m.title.color} on ${m.bubble.bg} = ${contrast(m.title.color, m.bubble.bg).toFixed(2)}:1 < 4.5:1`);
        assert.equal(m.title.inFrame, Number(n) === 13, `message ${n}: framed only for the picture`);
      }
      for (const n of [4, 16]) assert.equal(r[n - 1].titles, 0, `message ${n} (Dimas has no Position or Department): no line at all, no empty row`);
      for (const n of [2, 3, 5, 11, 14, 17, ...OWN, ...SYSTEM]) assert.equal(r[n - 1].titles, 0, `message ${n}: continuation/own/system never carries the line`);
      // No empty box where a line would be: Dimas's name sits at the same offset inside his bubble as a name always does.
      near(r[3].name.y - r[3].bubble.y, r[0].name.y - r[0].bubble.y, 1.5, 'name offset is the same with and without a line');
      await ctx.close();
    };
    await run(`title: Department on the first bubble of a run for a normal user, nothing for a person without one (${tag})`, titleCase(false));
    await run(`title: Position · Department for an Admin viewer (${tag})`, titleCase(true));

    await run(`title: a long line stays on one row with an ellipsis and never widens the bubble (${tag})`, async () => {
      const { ctx, page } = await open(fixture('group-admin'), { width, height: 2400 }, opts);
      const before = (await rows(page))[0].bubble.w;
      await page.evaluate(() => { document.querySelectorAll('#list .b-title')[0].textContent = 'Senior Supervisor Production Planning & Inventory Control Division · Production Planning'; });
      const m = (await rows(page))[0];
      assert.ok(m.title.over, 'text is cut (scrollWidth > clientWidth)'); assert.ok(m.title.h <= 15.5, `still one line (${m.title.h}px)`);
      assert.ok(m.bubble.r <= width + 0.5 && m.title.r <= m.bubble.r + 0.5, 'inside the bubble and the screen');
      assert.ok(m.bubble.w <= before + 200, 'bubble stays within its normal max width');
      const o = await page.evaluate(() => { const l = document.querySelector('#list'); return [l.scrollWidth, l.clientWidth]; });
      assert.ok(o[0] <= o[1] + 1, `no sideways scroll ${o}`);
      await ctx.close();
    });

    await run(`title: a DM bubble never shows it; the header and Group info do (${tag})`, async () => {
      const { ctx, page } = await open(fixture('dm'), { width, height: 2400 }, opts);
      assert.equal(await page.locator('#list .b-title').count(), 0, 'DM bubbles: no line (the header carries it)');
      await ctx.close();
      const cases = Object.fromEntries(fixture('people').split('<div data-case="').slice(1).map(s => { const i = s.indexOf('">'); return [s.slice(0, i), s.slice(i + 2).replace(/<\/div>$/, '')]; }));
      const dm = (k) => `<div class="chat-area m-detail"><div class="conv-pane"><div class="conv-header" style="width:${width < 500 ? 300 : 420}px"><div class="header-info"><div class="header-name-row"><span class="header-name">Person</span></div><div class="header-status-line" data-case="${k}">${cases[k]}</div></div></div></div></div>`;
      const members = (k) => `<div class="chat-area m-detail"><div class="chat-detail-panel on" style="width:${width < 500 ? 300 : 320}px"><div class="drawer on"><div class="tray-d"><div class="core-d"><div class="grp-section" data-case="${k}">${cases[k]}</div></div></div></div></div></div>`;
      const meas = (page, sel) => page.evaluate((s) => [...document.querySelectorAll(s)].map(e => { const q = e.getBoundingClientRect(); let bg = e, back = 'rgba(0,0,0,0)'; while (bg && /rgba\(0, 0, 0, 0\)|transparent/.test(back = getComputedStyle(bg).backgroundColor)) bg = bg.parentElement; return { text: e.textContent, h: q.height, over: e.scrollWidth > e.clientWidth, color: getComputedStyle(e).color, bg: back, ws: getComputedStyle(e).whiteSpace, to: getComputedStyle(e).textOverflow }; }), sel);
      for (const [who, texts] of [['user', ['Online · ICT', 'Away · Production', 'Online', 'Busy · PPIC', 'Last seen 5 min ago']], ['admin', ['Online · Asst. Manager 1 · ICT', 'Away · Supervisor · Production', 'Online', 'Busy · Senior Supervisor Production Planning & Inventory Control · PPIC', 'Last seen 5 min ago · QC Inspector']]]) {
        for (const [i, k] of [3, 1, 2, 4, 5].entries()) {
          const c = await open('', { width, height: 600 }, { ...opts, raw: dm(`dm-${who}-U${k}`) });
          const [t] = await meas(c.page, '.status-txt');
          assert.equal(t.text, texts[i], `DM header (${who}) U${k}`);
          assert.ok(t.h <= 20, `DM header one line (${t.h}px)`); assert.equal(t.ws, 'nowrap'); assert.equal(t.to, 'ellipsis');
          if (who === 'admin' && k === 4) assert.ok(t.over, 'a long title is cut with an ellipsis, not wrapped');
          assert.ok(contrast(t.color, t.bg) >= 4.5, `DM header text ${t.color} on ${t.bg}: ${contrast(t.color, t.bg).toFixed(2)}:1 < 4.5:1`);
          await c.ctx.close();
        }
        const c = await open('', { width, height: 900 }, { ...opts, raw: members(`members-${who}`) });
        const roles = await meas(c.page, '.grp-member .role');
        assert.deepEqual(roles.map(x => x.text), who === 'user'
          ? ['Online · ICT', 'You · Production', 'Online', 'Busy · PPIC', 'Offline']
          : ['Online · Asst. Manager 1 · ICT', 'You · Supervisor · Production', 'Online', 'Busy · Senior Supervisor Production Planning & Inventory Control · PPIC', 'Offline · QC Inspector']);
        assert.ok(roles.every(x => x.h <= 18 && x.ws === 'nowrap' && x.to === 'ellipsis'), 'Group info rows: one line, ellipsis ' + JSON.stringify(roles.map(x => [x.h, x.ws, x.to])));
        assert.ok(roles.every(x => contrast(x.color, x.bg) >= 4.5), `Group info line contrast: ${roles.map(x => contrast(x.color, x.bg).toFixed(2))}`);
        const hs = await c.page.evaluate(() => [...document.querySelectorAll('.grp-member')].map(e => e.getBoundingClientRect().height));
        assert.ok(Math.max(...hs) - Math.min(...hs) <= 1, `every row is the same height, with or without a line: ${hs}`);
        const tags = await c.page.evaluate(() => [...document.querySelectorAll('.grp-member .tag')].map(e => [e.textContent, e.getBoundingClientRect().right <= e.closest('.grp-member').getBoundingClientRect().right + 0.5]));
        assert.deepEqual(tags.map(t => t[0]), ['Owner', 'Admin']); assert.ok(tags.every(t => t[1]), 'Owner/Admin tag stays inside the row');
        if (who === 'admin') assert.ok(roles[3].over, 'a long title is cut with an ellipsis in Group info');
        await c.ctx.close();
      }
    });

    await run(`dm: no photos, no names, same 2px / 10px rhythm (${tag})`, async () => {
      const { ctx, page } = await open(fixture('dm'), { width, height: 2400 }, opts);
      const r = await rows(page);
      assert.ok(r.every(m => m.heads === 0 && m.avatarEls === 0), 'a DM never shows a photo or a name');
      const gap = (a, b) => r[b - 1].top - r[a - 1].bottom;
      near(gap(1, 2), 2, 0.6, 'inside a run'); near(gap(3, 4), 10, 1.5, 'between runs');
      near(r[1].bubble.x, r[0].bubble.x, 1, 'no photo column in a DM');
      await ctx.close();
    });
  }

  if (process.env.CHAT_RUNS_PERF === '1') {
    // 600 rows (a 256-member group's worth of history), real wheel input, 4x CPU slowdown like a low-spec PC. Numbers only.
    const big = Array.from({ length: +(process.env.CHAT_RUNS_COPIES || 12) }, (_, k) => fixture('group').replace(/data-msg-id="([0-9a-f]{8})-/g, (_, id) => `data-msg-id="${(k * 32 + parseInt(id, 16)).toString(16).padStart(8, '0')}-`)).join('');
    for (const dark of [false, true]) {
      const { ctx, page } = await open(big, { width: 1100, height: 800 }, { dark, xmas: false });
      const cdp = await ctx.newCDPSession(page); await cdp.send('Emulation.setCPUThrottlingRate', { rate: 4 });
      await page.evaluate(() => { window.__f = []; let last = performance.now(); (function tick(t) { window.__f.push(t - last); last = t; requestAnimationFrame(tick); })(last); });
      await page.mouse.move(500, 400);
      for (let i = 0; i < 90; i++) { await page.mouse.wheel(0, 140); await page.waitForTimeout(16); }
      const f = (await page.evaluate(() => window.__f)).slice(5).sort((a, b) => a - b);
      const p = (q) => f[Math.min(f.length - 1, Math.floor(f.length * q))].toFixed(1);
      console.log(`perf ${dark ? 'dark' : 'light'}: rows=${await page.locator('#list [data-msg-id]').count()} frames=${f.length} p50=${p(0.5)}ms p95=${p(0.95)}ms p99=${p(0.99)}ms max=${f[f.length - 1].toFixed(1)}ms over33ms=${f.filter(x => x > 33.4).length}`);
      await ctx.close();
    }
  }

  await browser.close();
  if (failures.length) { console.log(`\n${failures.length} failed`); process.exit(1); }
  console.log('\nall chat message-run cases passed');
})();
