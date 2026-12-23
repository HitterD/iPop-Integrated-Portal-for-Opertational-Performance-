// On phones the chat popup waits behind an open sheet or dialog (css/v6/notif-toast.css). Real Chromium, the real
// stylesheet, and the DOM the app keeps around: many dialogs stay in the page while closed, and none of those may
// hide the popup. No server. PW_CHROME picks a local Chrome.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const CSS = fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot/css/v6/notif-toast.css'), 'utf8');
const BTN = '<button>OK</button>';

// Closed or minimised, but still in the page.
const IDLE = {
  'whiteboard: closed template centre': `<div class="wb-tcov" hidden><div class="wb-tc" role="dialog" aria-modal="true">${BTN}</div></div>`,
  'whiteboard: closed side panel': `<div class="wb-panel wb-lib" role="dialog" hidden>${BTN}</div>`,
  'whiteboard: closed command palette': `<div class="wb-palov" hidden><div class="wb-pal" role="dialog">${BTN}</div></div>`,
  'org chart: closed editor': `<div class="oc-scrim"><div class="oc-modal" role="dialog" aria-modal="true">${BTN}</div></div>`,
  'meeting minimised with an alert up': `<div class="mr-meet mr-hidden" role="dialog"><div class="mr-scrim"><div class="mr-alert" role="alertdialog" aria-modal="true">${BTN}</div></div></div>`,
  'contact sheet closed': `<aside class="profile-sheet" role="dialog">${BTN}</aside>`,
  'admin inspector closed': `<div class="drawer adm-inspector" role="dialog">${BTN}</div>`,
  'directory card off': `<div class="dx-pop dx-off" role="dialog">${BTN}</div>`,
  'mail composer minimised': `<div class="outlook-composer minimized" role="dialog">${BTN}</div>`,
  'first-visit tour card': `<div class="tut-invite" role="dialog">${BTN}</div>`,
  // The bell popover is in the top bar of every page, open or not (Layout/BellPopover.razor).
  'bell popover closed': `<div class="bell-wrap"><div class="notif-pop "><div class="apple-notif-pop-card" role="dialog">${BTN}</div></div></div>`,
};

// Open: the popup must not sit on its buttons.
const OPEN = {
  'bottom sheet': `<div class="ph-scrim"></div><div class="ph-sheet" role="dialog" aria-modal="true">${BTN}</div>`,
  'confirm': `<div class="confirm-card" role="alertdialog" aria-modal="true">${BTN}</div>`,
  'whiteboard: open template centre': `<div class="wb-tcov"><div class="wb-tc" role="dialog" aria-modal="true">${BTN}</div></div>`,
  'whiteboard: open side panel': `<div class="wb-panel wb-lib" role="dialog">${BTN}</div>`,
  'org chart: open editor': `<div class="oc-scrim on"><div class="oc-modal" role="dialog" aria-modal="true">${BTN}</div></div>`,
  'meeting on screen': `<div class="mr-meet" role="dialog">${BTN}</div>`,
  'full-screen call': `<div class="callx-window m-call-full" role="dialog">${BTN}</div>`,
  'drawer without a role': `<div class="drawer on">${BTN}</div>`,
  'mail composer': `<div class="outlook-composer docked" role="dialog">${BTN}</div>`,
  'bell popover open': `<div class="notif-pop on"><div class="apple-notif-pop-card" role="dialog">${BTN}</div></div>`,
  // No element inside: the layer itself has to match, not something under it.
  'notes scrim': `<div class="nt-scrim"></div>`,
  'calendar rail scrim': `<div class="cal-rail-scrim"></div>`,
  'dialog with text only': `<div role="dialog">Saving…</div>`,
};

const page_ = layer => `<!doctype html><meta charset="utf-8"><style>${CSS}</style>${layer}
  <div class="float-stack"><aside class="ncp-corner-stack"><section class="ncp-card" role="dialog">${BTN}</section></aside></div>`;

(async () => {
  const browser = await chromium.launch(process.env.PW_CHROME ? { executablePath: process.env.PW_CHROME } : {});
  try {
    const page = await browser.newPage({ viewport: { width: 390, height: 844 } });
    const popup = () => page.evaluate(() => getComputedStyle(document.querySelector('.ncp-corner-stack')).display !== 'none');
    const wrong = [];
    for (const [cases, shown] of [[IDLE, true], [OPEN, false]]) {
      for (const [name, layer] of Object.entries(cases)) {
        await page.setContent(page_(layer));
        if (await popup() !== shown) wrong.push(`${name}: popup should be ${shown ? 'visible' : 'hidden'}`);
      }
    }
    await page.setContent(page_(IDLE['first-visit tour card']));
    assert.equal(await page.evaluate(() => getComputedStyle(document.querySelector('.tut-invite')).visibility), 'hidden',
      'the tour card steps aside while the popup shows');
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.setContent(page_(OPEN['bottom sheet']));
    if (!await popup()) wrong.push('desktop: popup should stay visible over a dialog');
    assert.deepEqual(wrong, []);
    console.log(`ok - ${Object.keys(IDLE).length} idle and ${Object.keys(OPEN).length} open cases`);
  } finally {
    await browser.close();
  }
})().catch(e => { console.error(e); process.exit(1); });
