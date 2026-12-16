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

async function newPage(browser, { theme = 'light', phone = false } = {}) {
  const ctx = await browser.newContext(phone
    ? { viewport: { width: 390, height: 844 }, deviceScaleFactor: 2, isMobile: true, hasTouch: true, userAgent: 'Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.0 Mobile/15E148 Safari/604.1' }
    : { viewport: { width: 1280, height: 800 } });
  await ctx.addInitScript(t => { try { localStorage.setItem('ipop-theme', t); } catch {} }, theme);
  const page = await ctx.newPage();
  const errors = [], logins = [];
  page.on('pageerror', e => errors.push(e.message));
  await page.route('**/api/**', r => {
    const req = r.request();
    if (req.url().includes('/api/auth/login') && req.method() === 'POST') {
      logins.push(req.postDataJSON());
      return r.fulfill({ contentType: 'application/json', body: JSON.stringify({ accessToken: 'x.y.z', refreshToken: 'r', accessTokenExpiresAt: new Date(Date.now() + 3600e3).toISOString(), mustChangePassword: true }) });
    }
    return r.fulfill({ status: 404, contentType: 'application/json', body: '{}' });
  });
  return { ctx, page, errors, logins };
}
// The card slides in on load; measure and photograph it once it has stopped moving.
const settle = page => page.waitForFunction(() => document.getAnimations().every(a => a.playState !== 'running' || a.effect?.getTiming().iterations === Infinity));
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

      await eye.click();                                               // a real mouse click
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
      await eye.click();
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
      await eye.click();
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

      await eyeOf(page, '#cp').click();                                // confirm only
      assert.equal((await state(page, '#np')).type, 'password');
      let cs = await state(page, '#cp');
      assert.equal(cs.type, 'text'); assert.ok(cs.focused); assert.equal(cs.value, 'Secret1234');
      await eyeOf(page, '#np').click();                                // then new, without touching confirm
      assert.equal((await state(page, '#np')).type, 'text');
      assert.equal((await state(page, '#cp')).type, 'text');
      await eyeOf(page, '#np').click();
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
      await eyeOf(page, '#pwd').tap();
      assert.equal((await state(page, '#pwd')).type, 'text');
      const e = await box(eyeOf(page, '#pwd'));
      assert.ok(e.width >= 44 && e.height >= 44, 'tap target is at least 44px');
      assert.ok(e.x + e.width <= inputBox.x + inputBox.width - 1, 'the eye sits inside the input on the phone');
      await shot(page, 'login-phone-shown');
      assert.deepEqual(errors, []);
      await ctx.close();
    }
    console.log('login-password-eye: all browser checks passed');
  } finally {
    await browser.close();
  }
})().catch(e => { console.error(e); process.exit(1); });
