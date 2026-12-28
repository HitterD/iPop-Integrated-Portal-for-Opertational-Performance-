// Mail drag & drop with REAL files: Chromium gets the drop through CDP Input.dispatchDragEvent with paths on disk
// (what Windows Explorer hands the browser), not a hand-built DragEvent. Synthetic origin, no server.
// BIGIS 66: a drop on the reading pane did nothing and said nothing (ipop.mailSplitDrop was missing in a stale ipop.js).
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');

const JS = f => path.join(__dirname, '../src/IPop.Web/wwwroot/js', f);
const PAGE = `<!doctype html><body style="margin:0">
<section class="mlx-read" style="position:relative;height:700px;width:900px">
  <div id="thread" style="height:300px">thread</div>
  <div class="mqr-e" id="zone" style="height:200px;position:relative"><textarea style="width:80%"></textarea>
    <span class="mqr-filewrap"><input type="file" class="mqr-file-input" multiple style="display:none"></span></div>
</section>`;

(async () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'mail-drop-'));
  const file = (name, text) => { const p = path.join(dir, name); fs.writeFileSync(p, text); return p; };
  const pdfA = file('report a.pdf', '%PDF-1.4 a'), pdfB = file('report b.pdf', '%PDF-1.4 b'), noExt = file('LICENSE', 'MIT');
  const folder = path.join(dir, 'a folder'); fs.mkdirSync(folder); file('a folder/inside.txt', 'x');
  const browser = await chromium.launch({ headless: true });
  try {
    const page = await browser.newPage({ viewport: { width: 1000, height: 800 } });
    const cdp = await page.context().newCDPSession(page);
    const errors = [];
    page.on('pageerror', e => errors.push(e.message));
    await page.route('http://mail.test/**', route => route.fulfill({ contentType: 'text/html', body: PAGE }));
    await page.goto('http://mail.test/');
    for (const f of ['ipop.js', 'micro.js', 'mail-attach.js']) await page.addScriptTag({ path: JS(f) });
    // What each "change" on the InputFile saw: the files it holds and the rows the page will show as refused.
    const arm = () => page.evaluate(() => {
      window.changes = []; window.paneAsked = 0;
      ipop._mailRejected = [];
      document.querySelector('.mqr-file-input').onchange = e => window.changes.push({ files: [...e.target.files].map(f => f.name), refused: (ipop._mailRejected || []).map(r => r.error) });
      ipopMailAttach.unbindPane('.mlx-read');
      ipopMailAttach.bindPane('.mlx-read', { invokeMethodAsync: async () => { window.paneAsked++; } }, 'Drop', 'hint');
      ipop.mailUnbindDropZone(document.getElementById('zone'));
      ipop.mailBindDropZone(document.getElementById('zone'), '.mqr-file-input', 'Drop', 'hint');
    });
    const drag = async (paths, x, y) => {
      const data = { items: [], files: paths, dragOperationsMask: 1 };
      await cdp.send('Input.dispatchDragEvent', { type: 'dragEnter', x: x - 30, y: y - 30, data });
      await cdp.send('Input.dispatchDragEvent', { type: 'dragOver', x, y, data });
      await cdp.send('Input.dispatchDragEvent', { type: 'drop', x, y, data });
      await page.waitForTimeout(150);
      return page.evaluate(() => ({ changes: window.changes, paneAsked: window.paneAsked, overlay: !!document.querySelector('.mi-drag-over') }));
    };
    const onPane = (paths) => drag(paths, 450, 150);      // the thread, outside the reply box
    const onReply = (paths) => drag(paths, 200, 400);     // inside the reply box
    const once = (r, files, refused = []) => { assert.deepEqual(r.changes, [{ files, refused }]); assert.equal(r.overlay, false, 'overlay must be gone after the drop'); };

    await arm(); once(await onPane([pdfA]), ['report a.pdf']);
    await arm(); const two = await onPane([pdfA, pdfB]); once(two, ['report a.pdf', 'report b.pdf']);
    await arm(); once(await onPane([noExt]), ['LICENSE']);
    await arm(); once(await onPane([folder, pdfA]), ['report a.pdf'], ["Folders can't be attached. Zip it, then attach the zip."]);
    await arm(); once(await onReply([pdfA, pdfB]), ['report a.pdf', 'report b.pdf']);
    await arm(); once(await onReply([noExt]), ['LICENSE']);
    await arm(); once(await onReply([folder, pdfA]), ['report a.pdf'], ["Folders can't be attached. Zip it, then attach the zip."]);

    // No reply open yet: the page is asked to open one, and the files follow once its input exists.
    await arm();
    await page.evaluate(() => { document.querySelector('.mqr-file-input').remove(); });
    const closed = await onPane([pdfA]);
    assert.equal(closed.paneAsked, 1);
    await page.evaluate(() => { const i = document.createElement('input'); i.type = 'file'; i.className = 'mqr-file-input'; i.multiple = true;
      i.onchange = e => window.changes.push({ files: [...e.target.files].map(f => f.name) }); document.querySelector('.mqr-filewrap').append(i); ipopMailAttach.flushPending(); });
    assert.deepEqual(await page.evaluate(() => window.changes), [{ files: ['report a.pdf'] }]);

    // A drop the page cannot read (stale ipop.js without mailSplitDrop, or an unreadable item) is never silent.
    for (const [label, breakIt] of [['missing', () => { delete ipop.mailSplitDrop; }], ['throws', () => { ipop.mailSplitDrop = () => { throw new Error('boom'); }; }], ['empty', () => { ipop.mailSplitDrop = () => ({ files: [], folders: [] }); }]]) {
      await page.reload(); for (const f of ['ipop.js', 'micro.js', 'mail-attach.js']) await page.addScriptTag({ path: JS(f) });
      await arm(); await page.evaluate(breakIt);
      for (const [where, fn] of [['pane', onPane], ['reply box', onReply]]) {
        await page.evaluate(() => { window.changes = []; });
        const r = await fn([pdfA]);
        assert.equal(r.changes.length, 1, `${where} / ${label}: the drop must reach the page`);
        assert.deepEqual(r.changes[0].files, []);
        assert.match(r.changes[0].refused[0], /Couldn't read what was dropped/, `${where} / ${label}: the person must be told`);
      }
    }
    assert.deepEqual(errors.filter(e => !/is not a function|boom/.test(e)), []);
    console.log('Real-file Mail drop passed: pane + reply box, 1 and 2 files, no extension, folder refused, reply opened late, unreadable drop reported.');
  } finally { await browser.close(); fs.rmSync(dir, { recursive: true, force: true }); }
})().catch(error => { console.error(error); process.exitCode = 1; });
