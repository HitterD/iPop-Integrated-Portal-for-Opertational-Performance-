// Editing a published News post with REAL input in Chromium, desktop and phone, against a real local API (nothing is stubbed):
// the stored body opens complete (formatting, image, videos, attachment), Update without an edit stores exactly the same body,
// typing and the toolbar add to it instead of replacing it, and Update stays disabled when the post or the editor cannot load.
// Going straight from one post to another ("switch"): everything on the page and every save belongs to the post in the address.
// Needs a throw-away stack (own Postgres + Redis, every external address on 127.0.0.1) and an Admin without MustChangePassword.
// Run: BASE=http://127.0.0.1:5932 API=http://127.0.0.1:5931 NIK=... PASSWORD=... node tests/news-edit.browser.cjs
// OUT=<dir> saves screenshots. ONLY=<regexp> picks steps, e.g. ONLY=phone or ONLY='desktop typing'.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');

const { BASE, API, NIK, PASSWORD, OUT, ONLY } = process.env;
for (const u of [BASE, API]) if (!/^http:\/\/(127\.0\.0\.1|localhost):\d+$/.test(u || '')) { console.error('BASE and API must be local addresses'); process.exit(2); }

const PNG = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAABAAAAAQCAYAAAAf8/9hAAAAFklEQVR42mNk+M9Qz0AEYBxVSF+FABJADveWkH6oAAAAAElFTkSuQmCC', 'base64');
const MP4 = Buffer.concat([Buffer.from([0, 0, 0, 24]), Buffer.from('ftypisom'), Buffer.from([0, 0, 2, 0]), Buffer.from('isomiso2'), Buffer.from([0, 0, 0, 8]), Buffer.from('mdat')]);
const PLAIN = 'First line\nSecond line\n\nDear <nama> & team, "quoted"  twice.';

let token, passed = 0, failed = 0;
async function api(method, path, body) {
  const form = body instanceof FormData;
  const res = await fetch(API + path, { method, headers: { ...(token && { Authorization: 'Bearer ' + token }), ...(!form && body && { 'Content-Type': 'application/json' }) }, body: form ? body : body && JSON.stringify(body) });
  const text = await res.text();
  assert.ok(res.ok, `${method} ${path} -> ${res.status} ${text.slice(0, 300)}`);
  return text ? JSON.parse(text) : null;
}
const file = (bytes, name, type) => { const f = new FormData(); f.append('file', new Blob([bytes], { type }), name); return f; };

async function richPost(title) {
  const { draft } = await api('POST', '/api/news/composer/drafts', { postId: null });
  const img = await api('POST', `/api/news/composer/drafts/${draft.id}/media?kind=image`, file(PNG, 'office.png', 'image/png'));
  const vid = await api('POST', `/api/news/composer/drafts/${draft.id}/media?kind=video`, file(MP4, 'tour.mp4', 'video/mp4'));
  const att = await api('POST', '/api/news/attachments', file(Buffer.from('%PDF-1.4\n%%EOF'), 'agenda.pdf', 'application/pdf'));
  const body = '<h2>Office move</h2><p>We move on <strong>Monday</strong>, <em>not</em> <u>Tuesday</u>. <a href="https://example.test/map">Map</a></p>'
    + '<p style="text-align: center"><span style="color: rgb(200, 0, 0)">Red and centred</span></p>'
    + '<ul><li>Boxes</li><li>Labels</li></ul><ol><li>Pack</li><li>Leave</li></ol><blockquote>Thank you</blockquote>'
    + '<table><tbody><tr><td>Floor</td><td>3</td></tr></tbody></table>'
    + `<figure data-news-media="${img.mediaId}"><figcaption>The new office</figcaption></figure>`
    + `<figure data-news-media="${vid.mediaId}"><figcaption>A tour</figcaption></figure>`
    + '<figure data-news-youtube="dQw4w9WgXcQ"><figcaption>On YouTube</figcaption></figure>'
    + '<figure data-news-video-url="https://example.test/a.mp4"><figcaption>Direct</figcaption></figure><p>Last words</p>';
  const saved = await api('PUT', `/api/news/composer/drafts/${draft.id}`, { baseVersion: draft.version, baseContentVersion: null,
    snapshot: { type: 'news', title, body, bodyFormat: 'html', coverMode: 'auto', targets: [], attachmentIds: [att.id],
      media: [img, vid].map((m, i) => ({ mediaId: m.mediaId, role: 'inline', sortOrder: i })) } });
  const { news } = await api('POST', `/api/news/composer/drafts/${draft.id}/publish`, { baseVersion: saved.draft.version, baseContentVersion: null, resetAcknowledgements: false, mode: 'publish' });
  return news.id;
}
async function plainPost(title) {
  const made = await api('POST', '/api/news', { type: 'news', title, body: PLAIN, requiresAcknowledgement: false, mode: 'publish' });
  return (made.news || made).id;
}
const stored = async id => {
  const p = await api('GET', '/api/news/' + id);
  return { title: p.title, body: p.body, bodyFormat: p.bodyFormat, cover: p.coverMediaId, coverMode: p.coverMode, files: (p.attachments || []).map(a => a.fileName), version: p.contentVersion };
};
const content = ({ version, ...rest }) => rest;

const EDITOR = '.nce-host .jodit-wysiwyg', UPDATE = '.nc-top-actions .nc-btn2.primary';

async function main() {
  const browser = await chromium.launch({ args: ['--host-resolver-rules=MAP * 127.0.0.1'] });
  const login = await api('POST', '/api/auth/login', { nik: NIK, password: PASSWORD, deviceFingerprint: 'news-edit' });
  token = login.accessToken;

  for (const phone of [false, true]) {
    const name = phone ? 'phone' : 'desktop';
    const ctx = await browser.newContext({ serviceWorkers: 'block', reducedMotion: 'reduce',
      ...(phone ? { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true } : { viewport: { width: 1400, height: 950 } }) });
    await ctx.route('**/appsettings*.json', r => r.fulfill({ json: { ApiBase: API } }));
    ctx.setDefaultTimeout(10000);
    const session = await api('POST', '/api/auth/login', { nik: NIK, password: PASSWORD, deviceFingerprint: 'news-edit-' + name });
    await ctx.addInitScript(t => { if (!localStorage.seeded) { localStorage.seeded = 1; localStorage.setItem('ipop.refresh', t); } }, session.refreshToken);

    if (phone) {   // first visit: the welcome sheet (the card about notifications is already answered)
      await api('PUT', '/api/me/ui-prefs/notif-card', 'dismissed');
      const page = await ctx.newPage();
      await page.goto(BASE + '/news');
      await page.locator('.m-onboarding button', { hasText: /skip/i }).first().tap({ timeout: 40000 });
      await page.locator('.m-onboarding').waitFor({ state: 'detached' });
      await page.waitForTimeout(500);
      await page.close();
    }

    const step = async (label, run) => {
      if (ONLY && !new RegExp(ONLY).test(name + ' ' + label)) return;
      const page = await ctx.newPage();
      const press = sel => phone ? page.locator(sel).first().tap() : page.locator(sel).first().click();
      const open = async id => {
        await page.goto(`${BASE}/news/${id}/edit`);
        await page.locator('.nc-title').waitFor({ timeout: 60000 });
        await page.waitForFunction(() => document.querySelector('.nc-title')?.value, null, { timeout: 20000 });
        await page.waitForTimeout(1500);
        const tour = page.locator('.tut-invite .tut-x');   // on a phone this card lies over the "Leave without saving?" sheet
        if (await tour.count()) { await press('.tut-invite .tut-x'); await tour.waitFor({ state: 'detached' }); }
      };
      const update = async id => {
        await press(UPDATE);
        await page.waitForURL(`**/news/${id}`, { timeout: 15000 });
      };
      const visits = [];
      page.on('framenavigated', f => visits.push(f.url()));
      try { await run({ page, press, open, update }); passed++; console.log(`ok   ${name}: ${label}`); }
      catch (e) { failed++; console.log(`FAIL ${name}: ${label}\n     ${String(e.message).split('\n').slice(0, 12).join('\n     ')}\n     visited ${visits.join(' ')}`); }
      if (OUT) await page.screenshot({ path: `${OUT}/${name}-${label.replace(/\W+/g, '-')}.png` }).catch(() => { });
      await page.close({ runBeforeUnload: false });
    };
    // The caret goes to the end of the last paragraph by a real click/tap on it.
    const typeAtEnd = async (page, press, text) => {
      await press(await page.locator(`${EDITOR} > *`).count() ? `${EDITOR} > :last-child` : EDITOR);
      await page.keyboard.press('Control+End');
      await page.keyboard.type(text, { delay: 15 });
    };

    await step('rich post opens complete, Update without an edit changes nothing', async ({ page, open, update }) => {
      const id = await richPost('Rich ' + name), before = await stored(id);
      await open(id);
      const text = await page.locator(EDITOR).innerText();
      for (const w of ['Office move', 'Monday', 'Boxes', 'Leave', 'Thank you', 'Floor', 'The new office', 'A tour', 'On YouTube', 'Direct', 'Last words']) assert.ok(text.includes(w), `"${w}" is missing from the editor: ${JSON.stringify(text.slice(0, 200))}`);
      for (const s of ['h2', 'strong', 'em', 'u', 'a[href]', 'ul li', 'ol li', 'blockquote', 'table td', 'span[style*=color]', 'p[style*=center]']) assert.ok(await page.locator(`${EDITOR} ${s}`).count(), s + ' is missing');
      const look = await page.locator(EDITOR).evaluate(e => { const css = s => getComputedStyle(e.querySelector(s)); return [parseFloat(css('h2').fontSize) > parseFloat(css('p').fontSize), css('ul').listStyleType, css('ol').listStyleType]; });
      assert.deepEqual(look, [true, 'disc', 'decimal'], 'headings and lists look like the reader');
      await page.waitForFunction(s => document.querySelector(s + ' figure img')?.naturalWidth > 0, EDITOR, { timeout: 5000 });
      assert.equal(await page.locator(`${EDITOR} figure img`).count(), 1, 'one image');
      assert.equal(await page.locator(`${EDITOR} figure .nce-vp`).count(), 3, 'three videos');
      assert.ok((await page.locator('.nc-att-list').innerText()).includes('agenda.pdf'), 'attachment name');
      if (OUT) await page.locator('.nce').screenshot({ path: `${OUT}/${name}-editor.png` });
      await update(id);
      const after = await stored(id);
      assert.deepEqual(content(after), content(before));
      assert.equal(after.version, before.version + 1, 'the update really ran');
    });

    await step('typing adds to the body', async ({ page, press, open, update }) => {
      const id = await richPost('Typing ' + name), before = await stored(id);
      await open(id);
      await typeAtEnd(page, press, ' and more');
      await page.waitForTimeout(3500);   // the autosave has run
      await update(id);
      const saved = await stored(id);
      assert.equal(saved.body, before.body.replace('Last words', 'Last words and more'));
      assert.deepEqual(saved.files, before.files);
      await open(id);
      await typeAtEnd(page, press, ' again');
      await update(id);   // straight away, before the editor has reported the change
      assert.equal((await stored(id)).body, before.body.replace('Last words', 'Last words and more again'));
    });

    await step('the toolbar works', async ({ page, press, open, update }) => {
      const id = await richPost('Toolbar ' + name), before = await stored(id);
      await open(id);
      await press(`${EDITOR} > :last-child`);
      await page.keyboard.press('End');
      await page.keyboard.press('Shift+Home');
      await press('.nce-bar [aria-label^="Bold"]');
      await page.waitForTimeout(500);
      await update(id);
      const after = await stored(id);
      assert.equal(after.body, before.body.replace('Last words', '<strong>Last words</strong>'));
    });

    await step('plain post keeps its lines', async ({ page, press, open, update }) => {
      const id = await plainPost('Plain ' + name), before = await stored(id);
      await open(id);
      const lines = (await page.locator(EDITOR).innerText()).replace(/\u00a0/g, ' ').trimEnd();
      assert.equal(lines.replace(/  /g, ' '), PLAIN.replace(/  /g, ' '));
      await page.locator('.nc-title').fill('Plain renamed ' + name);
      await update(id);
      const renamed = await stored(id);
      assert.deepEqual(content(renamed), { ...content(before), title: 'Plain renamed ' + name });
      await open(id);
      await typeAtEnd(page, press, ' More.');
      await update(id);
      const edited = await stored(id);
      assert.equal(edited.bodyFormat, 'html');
      assert.ok(/First line<br\/?>Second line<br\/?><br\/?>Dear &lt;nama&gt; &amp; team/.test(edited.body) && edited.body.includes('twice. More.'), edited.body);
    });

    await step('Update goes off when Jodit drops media after loading', async ({ page, press, open }) => {
      const id = await richPost('Late loss ' + name), before = await stored(id);
      // Jodit removes the id from a <div>; the composer itself always writes <figure>.
      await page.route('**/api/news/composer/drafts', async r => {
        if (r.request().method() !== 'POST') return r.continue();
        const res = await r.fetch(), json = await res.json();
        json.draft.snapshot.body = json.draft.snapshot.body.replace(/<figure (data-news-media[^>]*)>(.*?)<\/figure>/, '<div $1>$2</div>');
        await r.fulfill({ response: res, json });
      });
      await open(id);
      await press(`${EDITOR} > h2`);
      await page.keyboard.type('lost');
      await page.locator('.nc-conflict').waitFor();
      assert.ok(await page.locator(UPDATE).isDisabled());
      await page.waitForTimeout(2500);
      assert.deepEqual(await stored(id), before);
    });

    await step('Update is disabled when the post cannot load', async ({ page }) => {
      const id = await richPost('No post ' + name);
      await page.route('**/api/news/composer/drafts', r => r.request().method() === 'POST' ? r.fulfill({ status: 500, body: '' }) : r.continue());
      await page.goto(`${BASE}/news/${id}/edit`);
      await page.locator('.nc-conflict').waitFor({ timeout: 60000 });
      assert.ok(await page.locator(UPDATE).isDisabled());
    });

    await step('Update is disabled when the editor cannot load', async ({ page, open }) => {
      const id = await richPost('No editor ' + name);
      await page.route('**/jodit.fat.min.js*', r => r.abort());
      await open(id);
      assert.ok(await page.locator(UPDATE).isDisabled());
      assert.ok(await page.locator('.nc-conflict').count(), 'the author is told why');
    });

    // Straight from one composer to another: a real click on a link inside the app (no page load in between), or the browser's Back.
    const link = async (page, press, path) => {
      await page.evaluate(href => {
        document.getElementById('go')?.remove();
        const a = Object.assign(document.createElement('a'), { id: 'go', href, textContent: 'Go' });
        a.style.cssText = 'position:fixed;left:50%;top:40%;z-index:99999;padding:14px;background:#fff';
        document.body.append(a);
      }, path);
      await press('#go');
      await page.evaluate(() => document.getElementById('go').remove());
    };
    const shows = (page, title) => page.waitForFunction(([t, u]) => document.querySelector('.nc-title')?.value === t && !document.querySelector(u).disabled, [title, UPDATE], { timeout: 15000 });
    const leave = (page, yes) => page.locator('[role=dialog], [role=alertdialog], .modal').getByRole('button', { name: yes ? 'Leave' : 'Cancel', exact: true }).last()[phone ? 'tap' : 'click']();

    await step('switch: the second post is shown and updated, the first is untouched', async ({ page, press, open, update }) => {
      const a = await richPost('Switch A ' + name), b = await plainPost('Switch B ' + name), beforeA = await stored(a), beforeB = await stored(b);
      await open(a);
      await link(page, press, `/news/${b}/edit`);
      await shows(page, 'Switch B ' + name);
      const text = await page.locator(EDITOR).innerText();
      assert.ok(text.includes('Second line') && !text.includes('Office move'), text.slice(0, 200));
      assert.equal(await page.locator('.nc-att-list').count(), 0, "no attachment of the first post");
      await page.locator('.nc-title').fill('Switch B2 ' + name);
      await update(b);
      assert.deepEqual(content(await stored(b)), { ...content(beforeB), title: 'Switch B2 ' + name });
      assert.deepEqual(await stored(a), beforeA);
    });

    await step('switch: a late autosave of the first post stays in the first post', async ({ page, press, open, update }) => {
      const a = await richPost('Late A ' + name), b = await richPost('Late B ' + name), beforeA = await stored(a), beforeB = await stored(b);
      const puts = [];
      let free; const held = new Promise(r => { free = r; });
      await page.route('**/api/news/composer/drafts/*', async r => {
        if (r.request().method() !== 'PUT') return r.continue();
        puts.push(r.request().postDataJSON().snapshot);
        if (puts.length === 1) await held;
        await r.continue();
      });
      await open(a);
      await typeAtEnd(page, press, ' from A');
      for (let i = 0; i < 50 && !puts.length; i++) await page.waitForTimeout(100);
      assert.equal(puts.length, 1, 'the autosave of A is under way');
      await link(page, press, `/news/${b}/edit`);
      await leave(page, true);
      await shows(page, 'Late B ' + name);
      await typeAtEnd(page, press, ' from B');
      free();
      await page.waitForTimeout(2500);
      await update(b);
      assert.equal(puts[0].title, 'Late A ' + name);
      for (const p of puts.slice(1)) assert.ok(p.title === 'Late B ' + name && !p.body.includes('from A'), JSON.stringify(p).slice(0, 300));
      assert.equal((await stored(b)).body, beforeB.body.replace('Last words', 'Last words from B'));
      assert.deepEqual(await stored(a), beforeA);
      const draftA = (await api('GET', '/api/news/composer/drafts')).items.find(d => d.postId === a);
      assert.ok(draftA.snapshot.body.includes('Last words from A') && !draftA.snapshot.body.includes('from B'), "A's draft holds A's text only");
    });

    await step('switch: unsaved changes ask first, Cancel keeps them', async ({ page, press, open }) => {
      const a = await richPost('Guard A ' + name), b = await richPost('Guard B ' + name);
      await page.route('**/api/news/composer/drafts/*', r => r.request().method() === 'PUT' ? r.abort() : r.continue());
      await open(a);
      await page.locator('.nc-title').fill('Guard A typed ' + name);
      await link(page, press, `/news/${b}/edit`);
      await leave(page, false);
      assert.ok(page.url().endsWith(`/news/${a}/edit`), page.url());
      assert.equal(await page.locator('.nc-title').inputValue(), 'Guard A typed ' + name);
    });

    await step('switch: Update is off while the second post loads and when it fails', async ({ page, press, open }) => {
      const a = await richPost('Off A ' + name), b = await richPost('Off B ' + name);
      await open(a);
      let free; const held = new Promise(r => { free = r; });
      await page.route('**/api/news/composer/drafts', async r => {
        if (r.request().method() !== 'POST') return r.continue();
        await held;
        await r.fulfill({ status: 500, body: '' });
      });
      await link(page, press, `/news/${b}/edit`);
      await page.waitForTimeout(800);
      assert.ok(await page.locator(UPDATE).isDisabled(), 'off while loading');
      assert.equal(await page.locator('.nc-title').inputValue(), '');
      free();
      await page.locator('.nc-conflict').waitFor();
      assert.ok(await page.locator(UPDATE).isDisabled(), 'off after the failure');
    });

    await step('switch: to a new post, and Back to the edit', async ({ page, press, open }) => {
      const a = await richPost('New A ' + name), before = await stored(a);
      await open(a);
      await link(page, press, '/news/new');
      await page.locator('.nc-tt h1', { hasText: 'New post' }).waitFor();
      await shows(page, '');
      assert.equal((await page.locator(EDITOR).innerText()).trim(), '');
      assert.equal(await page.locator('.nc-att-list').count(), 0);
      await page.goBack();
      await shows(page, 'New A ' + name);
      assert.ok((await page.locator(EDITOR).innerText()).includes('Office move'));
      assert.deepEqual(await stored(a), before);
    });
    await ctx.close();
  }
  await browser.close();
  console.log(`${passed} passed, ${failed} failed`);
  process.exit(failed ? 1 : 0);
}
main().catch(e => { console.error(e); process.exit(1); });
