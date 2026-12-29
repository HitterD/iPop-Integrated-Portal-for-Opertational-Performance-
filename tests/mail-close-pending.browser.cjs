// Closing the New Message window asks the editor for words it has not reported yet (ipop.rte.pendingHtml, item 990).
// Real ipop.js + real Jodit in Chromium. Jodit tidies what it is given by itself (<b> -> <strong>, empty spans) without a
// "change": that is not typing, and must not turn an opened and closed reply into a new draft. No server.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const WWW = path.join(__dirname, '../src/IPop.Web/wwwroot');
const REPLY = '<p><br></p><p></p><blockquote><b>From:</b> A <i>person</i><br><span></span><p></p>Old <b>text</b></blockquote>';
const TYPES = { '.js': 'text/javascript', '.css': 'text/css' };

(async () => {
  const browser = await chromium.launch({ headless: true });
  try {
    for (const phone of [false, true]) {
      const page = await browser.newPage(phone ? { viewport: { width: 390, height: 844 }, hasTouch: true, isMobile: true } : { viewport: { width: 1200, height: 800 } });
      const errors = [];
      page.on('pageerror', e => errors.push(e.message));
      await page.route('http://mail.test/**', route => {
        const file = path.join(WWW, new URL(route.request().url()).pathname);
        if (file.startsWith(WWW) && fs.existsSync(file) && fs.statSync(file).isFile())
          return route.fulfill({ contentType: TYPES[path.extname(file)] || 'application/octet-stream', body: fs.readFileSync(file) });
        return route.fulfill({ contentType: 'text/html', body: '<!doctype html><base href="/"><body><div id="host"></div>' });
      });
      const editor = page.locator('#host [contenteditable=true]');
      const open = async html => {
        await page.goto('http://mail.test/');
        await page.addScriptTag({ url: 'js/ipop.js' });
        await page.evaluate(async h => {
          window.reported = [];
          const dotNet = { invokeMethodAsync: async (name, v) => { if (name === 'OnChange') window.reported.push(v); } };
          await ipop.rte.create(document.getElementById('host'), 'e', h, 'Write', dotNet);
        }, html);
        await editor.waitFor();
      };
      const pending = () => page.evaluate(() => ipop.rte.pendingHtml('e'));
      const reported = () => page.evaluate(() => window.reported);
      const press = () => phone ? editor.tap() : editor.click();
      const where = phone ? 'phone' : 'desktop';

      for (const [what, html, focus] of [['a reply', REPLY, false], ['a reply that was clicked in', REPLY, true],
        ['an empty message that was clicked in', '', true], ['an old draft', '<p>Old <b>draft</b><span></span></p><p></p>', true]]) {
        await open(html);
        if (focus) await press();
        await page.waitForTimeout(1000);
        assert.equal(await pending(), null, `${where}: ${what}, nothing typed: nothing pending`);
        assert.deepEqual(await reported(), [], `${where}: ${what}, nothing typed: nothing reported`);
      }

      // Real keys, read right after the last one.
      await open(REPLY);
      await press();
      await page.waitForTimeout(600);
      await page.keyboard.press('Control+Home');
      await page.keyboard.type('fast');
      assert.match(await pending() ?? '', /fast/, `${where}: just typed is pending`);
      await page.waitForTimeout(800);
      assert.match((await reported()).at(-1), /fast/);
      assert.equal(await pending(), null, `${where}: reported, nothing pending any more`);

      await page.keyboard.press('Backspace'); // Jodit handles this key itself
      assert.match(await pending() ?? '', /fas(?!t)/, `${where}: Backspace just before closing`);
      await page.waitForTimeout(800);

      // 0 ms between the last word and closing; and a template put in by code is not typing.
      assert.match(await page.evaluate(() => { document.execCommand('insertText', false, 'last'); return ipop.rte.pendingHtml('e'); }) ?? '', /last/, `${where}: same browser task`);
      await page.waitForTimeout(500);
      assert.equal(await page.evaluate(() => { ipop.rte.setHtml('e', '<p>Set <b>by</b> code</p>', true); return ipop.rte.pendingHtml('e'); }), null, `${where}: set by code`);
      await page.waitForTimeout(800);
      assert.equal(await pending(), null, `${where}: set by code, tidied later`);
      assert.deepEqual(errors, []);
      await page.close();
    }
    console.log('mail-close-pending: ok');
  } finally { await browser.close(); }
})().catch(e => { console.error(e); process.exit(1); });
