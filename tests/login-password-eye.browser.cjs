// Show/hide eye on password fields (item 87), in a real Chromium with real mouse and keyboard input.
// Needs the Web app served somewhere: BASE=http://127.0.0.1:5173 (dotnet run --project src/IPop.WebHost --urls ...).
// The API is mocked in the browser, so nothing is signed in anywhere. OUT=<dir> TAG=<name> also saves screenshots.
// Run: node tests/login-password-eye.browser.cjs   (needs the `playwright` package, same as the other *.browser.cjs)
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const BASE = process.env.BASE || 'http://127.0.0.1:5173';
const OUT = process.env.OUT, TAG = process.env.TAG || 'after';
if (OUT) fs.mkdirSync(OUT, { recursive: true });

const eyeOf = (page, input) => page.locator(`.pw-field:has(${input}) .pw-eye`);
const state = (page, id) => page.evaluate(i => { const e = document.querySelector(i); return { type: e.type, value: e.value, focused: document.activeElement === e, start: e.selectionStart, end: e.selectionEnd }; }, id);
const box = async loc => (await loc.boundingBox());

async function newPage(browser, { theme = 'light', phone = false, mustChange = true } = {}) {
  const ctx = await browser.newContext(phone
    ? { viewport: { width: 390, height: 844 }, deviceScaleFactor: 2, isMobile: true, hasTouch: true, userAgent: 'Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Mobile/15E148 Safari/604.1' }
    : { viewport: { width: 1280, height: 800 } });
  await ctx.addInitScript(t => { try { localStorage.setItem('ipop-theme', t); } catch {} }, theme);
  const page = await ctx.newPage();
  const errors = [], logins = [], puts = [];
  page.on('pageerror', e => errors.push(e.message));
  await page.route('**/api/**', r => {
    const req = r.request();
    if (req.url().includes('/api/auth/login') && req.method() === 'POST') {
      logins.push(req.postDataJSON());
      return r.fulfill({ contentType: 'application/json', body: JSON.stringify({ accessToken: 'x.y.z', refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: mustChange }) });
    }
    if (req.url().includes('/api/files/credential') && req.method() === 'PUT') {
      puts.push(req.postDataJSON());
      return r.fulfill({ status: 400, contentType: 'application/json', body: '{}' });
    }
    return r.fulfill({ status: 404, contentType: 'application/json', body: '{}' });
  });
  return { ctx, page, errors, logins, puts };
}
// The card slides in on load; measure and photograph it once it has stopped moving.
const settle = page => page.waitForFunction(() => document.getAnimations().every(a => a.playState !== 'running' || a.effect?.getTiming().iterations === Infinity));
// Toggling goes through Blazor (an async round trip), so after the click wait for the type to flip and for one
// frame (the caret put-back); a person never types within a millisecond of clicking, a script does.
const flip = async (page, eye, sel = '#pwd', how = 'click') => {
  const before = await page.evaluate(i => document.querySelector(i).type, sel);
  await (how === 'tap' ? eye.tap() : eye.click());
  await page.waitForFunction(([i, b]) => document.querySelector(i).type !== b, [sel, before]);
  await page.evaluate(() => new Promise(r => requestAnimationFrame(() => requestAnimationFrame(() => setTimeout(r, 0)))));
};
const shot = (page, name) => OUT ? page.screenshot({ path: path.join(OUT, `${TAG}-${name}.png`) }) : Promise.resolve();

(async () => {
  const browser = await chromium.launch({ headless: true });
  try {
    // ---- Login page: toggle with the mouse, focus and caret stay in the input ----
    {
      const { ctx, page, errors, logins } = await newPage(browser);
      await page.goto(BASE + '/login');
      await page.waitForSelector('#pwd');
      await page.waitForSelector('.pw-eye svg');                      // Lucide drew the eye
      await settle(page);
      const eye = eyeOf(page, '#pwd');
      assert.equal(await page.getAttribute('#pwd', 'autocomplete'), 'current-password');
      assert.equal(await eye.getAttribute('aria-label'), 'Show password');
      assert.equal(await eye.getAttribute('aria-pressed'), 'false');

      await page.fill('#nik', '20140312');
      await page.click('#pwd');
      await page.keyboard.type('Secret123');
      await page.keyboard.press('Home');
      for (let i = 0; i < 3; i++) await page.keyboard.press('ArrowRight');   // caret after "Sec"
      const inputBefore = await box(page.locator('#pwd'));
      await shot(page, 'login-light-hidden');

      await flip(page, eye);                                           // a real mouse click
      let s = await state(page, '#pwd');
      assert.equal(s.type, 'text'); assert.equal(s.value, 'Secret123');
      assert.ok(s.focused, 'the input keeps focus when the eye is clicked');
      assert.deepEqual([s.start, s.end], [3, 3], 'the caret stays where it was');
      assert.equal(await eye.getAttribute('aria-label'), 'Hide password');
      assert.equal(await eye.getAttribute('aria-pressed'), 'true');
      await page.waitForSelector('.pw-eye svg.lucide-eye-off');
      assert.deepEqual(await box(page.locator('#pwd')), inputBefore, 'no layout shift on toggle');
      const eyeBox = await box(eye);
      assert.ok(eyeBox.x + eyeBox.width <= inputBefore.x + inputBefore.width - 1 && eyeBox.y >= inputBefore.y && eyeBox.y + eyeBox.height <= inputBefore.y + inputBefore.height,
        'the eye sits inside the input border');
      await shot(page, 'login-light-shown');

      await page.keyboard.type('X');                                   // typing continues at the caret
      assert.equal((await state(page, '#pwd')).value, 'SecX' + 'ret123');
      await flip(page, eye);
      s = await state(page, '#pwd');
      assert.equal(s.type, 'password'); assert.ok(s.focused);

      // keyboard: Tab from the field reaches the eye, Space and Enter both toggle it
      await page.keyboard.press('Tab');
      assert.ok(await eye.evaluate(e => e === document.activeElement), 'the eye is the next Tab stop');
      await page.keyboard.press('Space');
      assert.equal((await state(page, '#pwd')).type, 'text');
      await page.keyboard.press('Enter');
      assert.equal((await state(page, '#pwd')).type, 'password');
      assert.equal(await page.locator('.pw-eye').count(), 1, 'one eye only (the browser reveal button is hidden)');

      // the sign-in request carries exactly what was typed, shown or not (the toggle changes no login logic)
      await page.focus('#pwd'); await page.keyboard.press('Control+A'); await page.keyboard.type('1234');
      await flip(page, eye);
      await page.click('button.btn[type=submit]');
      await page.waitForSelector('#np', { timeout: 15000 });
      assert.deepEqual(logins.map(l => [l.nik, l.password]), [['20140312', '1234']]);
      assert.deepEqual(errors, []);
      await ctx.close();
    }

    // ---- "Set your password": both fields, each on its own, next to the green validation border ----
    for (const theme of ['light', 'dark']) {
      const { ctx, page, errors } = await newPage(browser, { theme });
      await page.goto(BASE + '/login');
      await page.fill('#nik', '20140312'); await page.fill('#pwd', '1234');
      await page.click('button.btn[type=submit]');
      await page.waitForSelector('#np', { timeout: 15000 });
      await page.waitForSelector('.pw-eye svg');
      await settle(page);
      await page.click('#np'); await page.keyboard.type('Secret1234');
      await page.click('#cp'); await page.keyboard.type('Secret1234');
      assert.equal(await page.locator('.pw-eye').count(), 2);
      assert.equal(await page.getAttribute('#np', 'autocomplete'), 'new-password');
      assert.equal(await page.getAttribute('#cp', 'autocomplete'), 'new-password');
      await shot(page, `set-password-${theme}-hidden`);

      await flip(page, eyeOf(page, '#cp'), '#cp');                              // confirm only
      assert.equal((await state(page, '#np')).type, 'password');
      let cs = await state(page, '#cp');
      assert.equal(cs.type, 'text'); assert.ok(cs.focused); assert.equal(cs.value, 'Secret1234');
      await flip(page, eyeOf(page, '#np'), '#np');                                // then new, without touching confirm
      assert.equal((await state(page, '#np')).type, 'text');
      assert.equal((await state(page, '#cp')).type, 'text');
      await flip(page, eyeOf(page, '#np'), '#np');
      assert.equal((await state(page, '#np')).type, 'password');
      assert.equal((await state(page, '#cp')).type, 'text');
      // the green "all requirements met" state still follows the typing
      assert.equal(await page.locator('ul.req li.ok').count(), 4);
      assert.equal(await page.isEnabled('button.btn[type=submit]'), true);
      await page.focus('#cp');
      await shot(page, `set-password-${theme}-shown`);
      assert.deepEqual(errors, []);
      await ctx.close();
    }

    // ---- Phone login ----
    {
      const { ctx, page, errors } = await newPage(browser, { phone: true });
      await page.goto(BASE + '/login');
      await page.waitForSelector('#pwd');
      await page.waitForSelector('.pw-eye svg');
      await settle(page);
      assert.ok(await page.locator('.m-login').count() > 0, 'the phone login layout is used');
      await page.fill('#pwd', 'Secret123');
      const inputBox = await box(page.locator('#pwd'));
      await flip(page, eyeOf(page, '#pwd'), '#pwd', 'tap');
      assert.equal((await state(page, '#pwd')).type, 'text');
      const e = await box(eyeOf(page, '#pwd'));
      assert.ok(e.width >= 44 && e.height >= 44, 'tap target is at least 44px');
      assert.ok(e.x + e.width <= inputBox.x + inputBox.width - 1, 'the eye sits inside the input on the phone');
      await shot(page, 'login-phone-shown');
      assert.deepEqual(errors, []);
      await ctx.close();
    }
    // ---- What the sign-in sends after the eye was used (login is critical: the password must arrive whole) ----
    const signIn = async (name, steps, { blockHelper = false } = {}) => {
      const { ctx, page, errors, logins } = await newPage(browser);
      if (blockHelper) await page.route('**/js/password-field.js*', r => r.fulfill({ status: 404, body: '' }));
      await page.goto(BASE + '/login');
      await page.waitForSelector('.pw-eye svg');
      await settle(page);
      await page.fill('#nik', '20140312');
      await page.click('#pwd');
      await steps(page, eyeOf(page, '#pwd'));
      await page.waitForSelector('#np', { timeout: 15000 });
      assert.deepEqual(logins.map(l => l.password), [name.expect], name.label);
      assert.deepEqual(errors, [], name.label);
      await ctx.close();
    };
    // toggle -> type more -> Enter submits the whole value
    await signIn({ label: 'eye, type more, Enter', expect: 'Secret99' }, async (page, eye) => {
      await page.keyboard.type('Sec'); await flip(page, eye);
      assert.equal((await state(page, '#pwd')).type, 'text');
      await page.keyboard.type('ret99'); await page.keyboard.press('Enter');
    });
    // type AFTER the toggle, then click Sign in without toggling back
    await signIn({ label: 'eye, type, Sign in', expect: 'abcDEF' }, async (page, eye) => {
      await page.keyboard.type('abc'); await flip(page, eye);
      await page.keyboard.type('DEF');
      assert.equal((await state(page, '#pwd')).type, 'text');
      await page.click('button.btn[type=submit]');
    });
    // shown first, hidden again, typed in between
    await signIn({ label: 'eye twice', expect: 'Pass1234' }, async (page, eye) => {
      await flip(page, eye); await page.keyboard.type('Pass'); await flip(page, eye); await page.keyboard.type('1234');
      assert.equal((await state(page, '#pwd')).type, 'password');
      await page.keyboard.press('Enter');
    });
    // password-field.js failed to load: the eye still flips the type and the sign-in still gets the value
    await signIn({ label: 'no helper js', expect: '1234' }, async (page, eye) => {
      assert.equal(await page.evaluate(() => typeof window.ipopPw), 'undefined');
      await page.keyboard.type('1234'); await flip(page, eye);
      assert.equal((await state(page, '#pwd')).type, 'text');
      await page.click('button.btn[type=submit]');
    }, { blockHelper: true });

    // ---- NAS sign-in dialog (Files): the password typed around the eye reaches the save request ----
    {
      const { ctx, page, puts } = await newPage(browser, { mustChange: false });
      await page.goto(BASE + '/login');
      await page.waitForSelector('.pw-eye svg');
      await page.fill('#nik', '20140312'); await page.fill('#pwd', 'x');
      await page.click('button.btn[type=submit]');
      await page.waitForURL('**/dashboard');
      await page.evaluate(() => window.Blazor.navigateTo('/files'));   // in-app: a reload would drop the in-memory sign-in
      await page.locator('.tut-invite button.tut-x').click();          // the first-visit tour card covers the button
      await page.locator('button.fx-primary').first().click();
      await page.waitForSelector('#nas-pass');
      await page.fill('#nas-user', 'dimas');
      const eye = eyeOf(page, '#nas-pass');
      await page.click('#nas-pass'); await page.keyboard.type('Nas');
      await flip(page, eye, '#nas-pass');
      await page.keyboard.type('Pass1');
      assert.equal(await page.inputValue('#nas-pass'), 'NasPass1');
      await page.locator('button.btn', { hasText: /^Sign in to/ }).click();
      await page.waitForTimeout(500);
      assert.equal(puts.length, 1, 'one save request');
      assert.equal(puts[0].username, 'dimas'); assert.equal(puts[0].password, 'NasPass1');
      await ctx.close();
    }
    console.log('login-password-eye: all browser checks passed');
  } finally {
    await browser.close();
  }
})().catch(e => { console.error(e); process.exit(1); });
