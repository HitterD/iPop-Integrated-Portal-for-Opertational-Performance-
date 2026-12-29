// Shell sidebar (item 99): the white "open page" tab must sit exactly behind the active menu link, the active label
// must stay readable, and the collapsed rail's account menu must open fully inside the window. Real Chromium, real
// mouse clicks on the sidebar, Back/Forward, deep links, collapse/expand and window resizes, light and dark, with the
// Christmas theme on (December look: the tree group is `position: relative`, which is what moved the tab) and off.
// Needs the Web app served somewhere: BASE=http://127.0.0.1:5173 (dotnet run --project src/IPop.WebHost --urls ...).
// The API is mocked in the browser (an Admin signed in), so nothing real is touched.
// OUT=<dir> TAG=<name> also saves screenshots. CHROME=<path> uses an installed Chromium.
// Run: node tests/shell-sidebar-pill.browser.cjs   (needs the `playwright` package, same as the other *.browser.cjs)
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const BASE = process.env.BASE || 'http://127.0.0.1:5173';
const OUT = process.env.OUT, TAG = process.env.TAG || 'after';
if (OUT) fs.mkdirSync(OUT, { recursive: true });

const ROUTES = [
  ['Dashboard', '/dashboard'], ['Directory', '/directory'], ['Projects', '/projects'], ['Notes', '/notes'],
  ['Tickets', '/tickets'], ['The Hub', '/hub'], ['Chat', '/chat'], ['Mail', '/mail'], ['News & Memos', '/news'],
  ['Calls & Meetings', '/calls'], ['Notifications', '/notifications'], ['Files', '/files'], ['Calendar', '/calendar'],
  ['Admin settings', '/admin'],
];
const ME = { nik: '0001', name: 'Demo User', position: 'Engineer', department: 'ICT', departmentCode: 'ICT', site: 'HQ', siteCode: 'HQ',
  manager: null, email: 'demo@example.test', extension: null, location: null, status: 'online', roles: ['Admin'] };

async function newPage(browser, { theme = 'light', width = 1440, height = 900 } = {}) {
  const ctx = await browser.newContext({ viewport: { width, height } });
  await ctx.addInitScript(t => { try { localStorage.setItem('ipop-theme', t); localStorage.setItem('ipop.refresh', 'r'); } catch {} }, theme);
  const page = await ctx.newPage();
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  await page.route('**/api/**', r => {
    const p = new URL(r.request().url()).pathname;
    const json = body => r.fulfill({ contentType: 'application/json', body: JSON.stringify(body) });
    if (p === '/api/auth/refresh') return json({ accessToken: 'x.y.z', refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: false });
    if (p === '/api/directory/me') return json(ME);
    if (p === '/api/me/permissions') return json(['hub.use']);
    return r.fulfill({ status: 404, contentType: 'application/json', body: '{}' });
  });
  return { ctx, page, errors };
}

// The tab slides in over ~0.4 s and the page animates in; measure once everything has stopped moving.
async function settle(page, route) {
  await page.waitForFunction(r => {
    const a = document.querySelector('.sidebar .nav-item.active');
    const g = document.querySelector('.sidebar .nav-glide:not(.out)');
    return a && g && ('/' + a.getAttribute('href').replace(/^\//, '')) === r && !document.querySelector('.sidebar .nav-glide.out') &&
      !document.querySelector('.sidebar.tab-pending') && getComputedStyle(g).opacity === '1';
  }, route, { timeout: 60000 });
  await page.waitForFunction(() => document.getAnimations().every(a => a.playState !== 'running' || a.effect?.getTiming().iterations === Infinity));
  await page.evaluate(() => new Promise(r => requestAnimationFrame(() => requestAnimationFrame(() => setTimeout(r, 120)))));
}

// Everything the assertions need, read in one go so nothing moves between reads.
const measure = page => page.evaluate(() => {
  const box = e => { const b = e.getBoundingClientRect(); return { left: b.left, top: b.top, right: b.right, bottom: b.bottom, width: b.width, height: b.height }; };
  const rgb = c => {
    const m = c.match(/color\(srgb ([\d.]+) ([\d.]+) ([\d.]+)/);
    if (m) return [m[1], m[2], m[3]].map(v => v * 255);
    return (c.match(/[\d.]+/g) || []).slice(0, 3).map(Number);
  };
  const lum = c => { const [r, g, b] = rgb(c).map(v => { v /= 255; return v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; }); return 0.2126 * r + 0.7152 * g + 0.0722 * b; };
  const contrast = (a, b) => { const [x, y] = [lum(a), lum(b)].sort((p, q) => q - p); return (x + 0.05) / (y + 0.05); };
  const side = document.querySelector('.sidebar'), glide = document.querySelector('.sidebar .nav-glide:not(.out)');
  const items = [...side.querySelectorAll('.nav-item')];
  const actives = items.filter(i => i.classList.contains('active'));
  const collapsed = document.querySelector('.shell').classList.contains('collapsed');
  const glideBg = getComputedStyle(glide).backgroundColor, frameBg = getComputedStyle(side).backgroundColor;
  const label = i => i.querySelector('.lbl');
  return {
    actives: actives.map(i => i.getAttribute('href')),
    glideTransform: getComputedStyle(glide).transform,
    curves: ['::before', '::after'].map(p => ({ width: getComputedStyle(glide, p).width, height: getComputedStyle(glide, p).height })),
    glide: box(glide), glideOpacity: +getComputedStyle(glide).opacity, glideBg, frameBg, collapsed,
    items: items.map(i => ({ href: i.getAttribute('href'), box: box(i), active: i.classList.contains('active'),
      labelColor: getComputedStyle(label(i)).color, labelVisible: label(i).getBoundingClientRect().width > 0 })),
    contrast: items.map(i => ({ href: i.getAttribute('href'), active: i.classList.contains('active'),
      vsBackdrop: contrast(getComputedStyle(label(i)).color, i.classList.contains('active') ? glideBg : frameBg) })),
    scroller: (() => { const s = side.querySelector('.nav-scroll'); const b = box(s); return b; })(),
  };
});

// The pill is behind the active link, nothing else wears the active look, and every label can be read.
function check(m, where) {
  assert.equal(m.actives.length, 1, `${where}: exactly one active link (got ${m.actives})`);
  const a = m.items.find(i => i.active), g = m.glide;
  assert.ok(m.glideOpacity === 1, `${where}: the tab is visible`);
  // Item 931: placed by `top`, not transform, or its edges are anti-aliased into grey lines at 125%/150%.
  assert.equal(m.glideTransform, 'none', `${where}: the resting tab is not transformed`);
  // Item 931: same curve above and below, and the tab runs past the menu's edge so no hairline shows at 125%/150%.
  assert.deepEqual(m.curves[0], m.curves[1], `${where}: upper and lower curve are the same size`);
  assert.ok(g.right >= m.scroller.right + 1, `${where}: the tab runs past the menu edge (${g.right} vs ${m.scroller.right})`);
  const centre = (b) => (b.top + b.bottom) / 2;
  assert.ok(Math.abs(centre(g) - centre(a.box)) <= 2, `${where}: tab centre ${centre(g).toFixed(1)} vs ${a.href} centre ${centre(a.box).toFixed(1)}`);
  const overlap = Math.min(g.bottom, a.box.bottom) - Math.max(g.top, a.box.top);
  assert.ok(overlap >= a.box.height * 0.9, `${where}: the tab covers ${a.href} (overlap ${overlap.toFixed(1)} of ${a.box.height.toFixed(1)})`);
  assert.ok(Math.min(g.right, a.box.right) - Math.max(g.left, a.box.left) >= a.box.width * 0.5, `${where}: the tab is beside the ${a.href} row`);
  for (const i of m.items.filter(i => !i.active)) {
    const o = Math.min(g.bottom, i.box.bottom) - Math.max(g.top, i.box.top);
    assert.ok(o <= 3, `${where}: the tab must not cover ${i.href} (overlap ${o.toFixed(1)}px)`);
  }
  if (!m.collapsed) {
    for (const c of m.contrast.filter(c => c.vsBackdrop < 4.5 && c.href)) {
      assert.fail(`${where}: ${c.active ? 'active' : 'inactive'} label of ${c.href} is hard to read (contrast ${c.vsBackdrop.toFixed(2)}:1)`);
    }
  }
}

const shot = (page, name) => OUT ? page.screenshot({ path: path.join(OUT, `${TAG}-${name}.png`) }) : Promise.resolve();
const link = (page, route) => page.locator(`.sidebar .nav-item[href="${route.replace(/^\//, '')}"], .sidebar .nav-item[href="${route}"]`).first();

async function checkHere(page, route, where, name) {
  await settle(page, route);
  check(await measure(page), where);
  if (name) await shot(page, name);
}

// Real clicks on every menu link in turn; the tab has to follow each one and stay behind it.
async function clickThrough(page, where, shotPrefix) {
  for (const [label, route] of ROUTES) {
    await link(page, route).click();
    await page.waitForURL(u => u.pathname.startsWith(route), { timeout: 30000 });
    await checkHere(page, route, `${where} → ${label}`, shotPrefix && ['files', 'calendar'].includes(route.slice(1)) ? `${shotPrefix}-${route.slice(1)}` : null);
  }
}

// The collapsed rail's account menu: whole menu inside the window, beside the rail, every label readable.
async function checkAccountMenu(page, where, name) {
  await page.locator('.sidebar-foot .me-card').click();
  await page.waitForSelector('.me-menu');
  await page.waitForFunction(() => document.getAnimations().every(a => a.playState !== 'running' || a.effect?.getTiming().iterations === Infinity));
  const r = await page.evaluate(() => {
    const vw = innerWidth, vh = innerHeight, m = document.querySelector('.me-menu').getBoundingClientRect();
    const rail = document.querySelector('.sidebar').getBoundingClientRect();
    const buttons = [...document.querySelectorAll('.me-menu button')].map(b => {
      const t = b.getBoundingClientRect(), mid = document.elementFromPoint(t.left + t.width / 2, t.top + t.height / 2);
      const text = [...b.childNodes].find(n => n.nodeType === 3 && n.textContent.trim());
      const range = document.createRange(); range.selectNodeContents(b);
      const tr = range.getBoundingClientRect();
      return { text: b.textContent.trim(), inside: t.left >= 0 && t.right <= vw && t.top >= 0 && t.bottom <= vh,
        reachable: !!mid && b.contains(mid), textInside: tr.right <= t.right + 0.5 && tr.left >= t.left - 0.5 && !!text };
    });
    return { menu: { left: m.left, top: m.top, right: m.right, bottom: m.bottom }, vw, vh, railRight: rail.right, buttons };
  });
  assert.ok(r.menu.left >= 0 && r.menu.top >= 0 && r.menu.right <= r.vw && r.menu.bottom <= r.vh, `${where}: account menu inside the window ${JSON.stringify(r.menu)} in ${r.vw}x${r.vh}`);
  assert.ok(r.menu.left >= r.railRight - 1, `${where}: account menu opens beside the rail (left ${r.menu.left}, rail ends ${r.railRight})`);
  assert.deepEqual(r.buttons.map(b => b.text), ['Edit profile', 'Change password', 'Sign out']);
  for (const b of r.buttons) {
    assert.ok(b.inside && b.reachable && b.textInside, `${where}: "${b.text}" fully visible and clickable ${JSON.stringify(b)}`);
  }
  await shot(page, name);
  await page.keyboard.press('Escape');
  await page.mouse.click(r.vw - 40, 5); // anywhere else closes it
  await page.waitForSelector('.me-menu', { state: 'detached', timeout: 5000 }).catch(() => {});
}

async function collapse(page, on) {
  const now = await page.evaluate(() => document.querySelector('.shell').classList.contains('collapsed'));
  if (now === on) return;
  await page.locator('.collapse-btn').click();
  await page.waitForFunction(c => document.querySelector('.shell').classList.contains('collapsed') === c, on);
}

async function scenario(browser, { theme, xmas }) {
  const name = `${theme}${xmas ? '-xmas' : ''}`;
  const { ctx, page, errors } = await newPage(browser, { theme });
  try {
    // First load on a page whose link is in the lower group: the case in the owner's screenshots.
    await page.goto(BASE + '/files');
    await page.waitForSelector('.sidebar .nav-item.active', { timeout: 90000 });
    await page.evaluate(x => window.ipopSeasonal && ipopSeasonal.setOptOut(!x), xmas);
    assert.equal(await page.evaluate(() => document.documentElement.classList.contains('theme-xmas')), xmas, `${name}: Christmas theme state`);
    await checkHere(page, '/files', `${name} first load /files`, `${name}-first-load`);

    await clickThrough(page, `${name} click`, name);

    // Back / Forward re-seat the tab.
    await page.goBack(); await page.waitForURL(u => u.pathname.startsWith('/calendar') || u.pathname.startsWith('/files'));
    const here = new URL(page.url()).pathname;
    await checkHere(page, ROUTES.find(r => here.startsWith(r[1]))[1], `${name} back`);
    await page.goBack(); await page.waitForTimeout(300);
    await checkHere(page, ROUTES.find(r => new URL(page.url()).pathname.startsWith(r[1]))[1], `${name} back x2`);
    await page.goForward(); await page.waitForTimeout(300);
    await checkHere(page, ROUTES.find(r => new URL(page.url()).pathname.startsWith(r[1]))[1], `${name} forward`);

    // Collapse and expand: the tab re-seats on the same link, and keeps following clicks while collapsed.
    await link(page, '/calendar').click(); await page.waitForURL(/\/calendar/);
    await checkHere(page, '/calendar', `${name} before collapse`);
    await collapse(page, true);
    await checkHere(page, '/calendar', `${name} collapsed /calendar`, `${name}-collapsed-calendar`);
    await checkAccountMenu(page, `${name} collapsed`, `${name}-collapsed-menu`);
    await clickThrough(page, `${name} collapsed click`);
    await collapse(page, false);
    await checkHere(page, '/admin', `${name} expanded again`);
    await collapse(page, true); await collapse(page, false); await collapse(page, true); // quick toggling mid-transition
    await collapse(page, false);
    await checkHere(page, '/admin', `${name} after toggling`);

    // Window resize: a short screen scrolls the menu, a wide one re-spaces it.
    for (const [w, h] of [[1366, 700], [1100, 640], [1920, 1030], [1440, 900]]) {
      await page.setViewportSize({ width: w, height: h });
      await page.waitForTimeout(250);
      await link(page, '/files').click(); await page.waitForURL(/\/files/);
      await checkHere(page, '/files', `${name} resized ${w}x${h}`, w === 1366 ? `${name}-short` : null);
    }
  } finally { await ctx.close(); }
  assert.deepEqual(errors, [], `${name}: no page errors`);

  // Short window: the menu scrolls, and opening on a lower page must scroll the active link into view (the scroll
  // target was measured the same wrong way as the tab: from the Christmas group instead of the menu).
  if (theme === 'light') {
    for (const [label, route] of [['Files', '/files'], ['Calendar', '/calendar'], ['Admin settings', '/admin']]) {
      const { ctx: c3, page: p3 } = await newPage(browser, { theme, width: 1280, height: 520 });
      try {
        await p3.goto(BASE + route);
        await p3.waitForSelector('.sidebar .nav-item.active', { timeout: 90000 });
        await p3.evaluate(x => window.ipopSeasonal && ipopSeasonal.setOptOut(!x), xmas);
        await settle(p3, route);
        await p3.waitForFunction(() => { const s = document.querySelector('.sidebar .nav-scroll'); return s.scrollHeight > s.clientHeight; });
        await p3.waitForTimeout(500); // a smooth scroll may still be running
        const r = await p3.evaluate(() => {
          const s = document.querySelector('.sidebar .nav-scroll').getBoundingClientRect(), a = document.querySelector('.sidebar .nav-item.active').getBoundingClientRect();
          return { scrollTop: document.querySelector('.sidebar .nav-scroll').scrollTop, top: a.top - s.top, bottom: s.bottom - a.bottom };
        });
        assert.ok(r.scrollTop > 0, `${name} short window ${label}: the menu scrolled (scrollTop ${r.scrollTop})`);
        assert.ok(r.top >= 0 && r.bottom >= 0, `${name} short window ${label}: active link fully in view (${JSON.stringify(r)})`);
        check(await measure(p3), `${name} short window ${label}`);
        // Item 931: the last row scrolls to the very end, or the "More" fade and button stay on top of its tab.
        if (label === 'Admin settings') {
          assert.ok(!await p3.evaluate(() => document.querySelector('.sidebar .nav-wrap').classList.contains('can-down')), `${name} short window: nothing left below the last row`);
        }
        await shot(p3, `${name}-short-${route.slice(1)}`);
      } finally { await c3.close(); }
    }
  }

  // Deep links: a cold load straight onto each route (the tab is placed before anything has been clicked).
  for (const [label, route] of ROUTES) {
    const { ctx: c2, page: p2, errors: e2 } = await newPage(browser, { theme });
    try {
      await p2.goto(BASE + route);
      await p2.waitForSelector('.sidebar .nav-item.active', { timeout: 90000 });
      await p2.evaluate(x => window.ipopSeasonal && ipopSeasonal.setOptOut(!x), xmas);
      await checkHere(p2, route, `${name} deep link ${label}`);
    } finally { await c2.close(); }
  }
}

(async () => {
  const browser = await chromium.launch({ headless: true, ...(process.env.CHROME ? { executablePath: process.env.CHROME } : {}) });
  try {
    for (const s of [{ theme: 'light', xmas: true }, { theme: 'dark', xmas: true }, { theme: 'light', xmas: false }]) {
      await scenario(browser, s);
      console.log(`ok  ${s.theme}${s.xmas ? ' + Christmas' : ''}`);
    }
  } finally { await browser.close(); }
  console.log('shell sidebar pill: all checks passed');
})().catch(e => { console.error(e); process.exit(1); });
