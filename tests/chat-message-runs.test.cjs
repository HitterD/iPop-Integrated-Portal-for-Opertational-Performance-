// Sender-name colours in the chat list (chat people grouping, part B): 12 per person, readable on every bubble they can sit on.
// Reads the real css/modules/chat/message-runs.css; no browser. WCAG 2.x contrast >= 4.5:1 for 12.5px/650 text.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const css = fs.readFileSync(path.join(__dirname, '../src/IPop.Web/wwwroot/css/modules/chat/message-runs.css'), 'utf8');
const block = (re) => { const m = css.match(re); assert.ok(m, `block ${re} missing`); return m[1]; };
const vars = (b) => Object.fromEntries([...b.matchAll(/--nm-(\d+):\s*(#[0-9a-fA-F]{6})/g)].map(m => [Number(m[1]), m[2]]));
const light = vars(block(/:root\s*\{([^}]*)\}/)), dark = vars(block(/\[data-theme="dark"\]\s*\{([^}]*)\}/));

const lin = (c) => { c /= 255; return c <= 0.03928 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4; };
const lum = (hex) => { const n = parseInt(hex.slice(1), 16); return 0.2126 * lin(n >> 16) + 0.7152 * lin((n >> 8) & 255) + 0.0722 * lin(n & 255); };
const ratio = (a, b) => { const [x, y] = [lum(a), lum(b)].sort((p, q) => q - p); return (x + 0.05) / (y + 0.05); };

// Received bubble per theme: #E9E9EB (v6/chat.css), white (Christmas surface, jumbo-emoji name chip); dark --surface-3 #2a2f33, --surface #1e2225 / #201f1c (core/tokens.css, ipop.css).
const LIGHT_BG = ['#E9E9EB', '#FFFFFF'], DARK_BG = ['#2a2f33', '#1e2225', '#201f1c'];

for (const [name, set, bgs] of [['light', light, LIGHT_BG], ['dark', dark, DARK_BG]]) {
  assert.equal(Object.keys(set).length, 12, `${name}: 12 colours`);
  assert.equal(new Set(Object.values(set).map(h => h.toLowerCase())).size, 12, `${name}: 12 distinct colours`);
  for (const [i, hex] of Object.entries(set)) for (const bg of bgs)
    assert.ok(ratio(hex, bg) >= 4.5, `${name} --nm-${i} ${hex} on ${bg}: ${ratio(hex, bg).toFixed(2)}:1 < 4.5:1`);
}
// Every slot has its class, so AvatarPalette.NameIndex(0..11) always lands on a colour.
for (let i = 0; i < 12; i++) assert.ok(css.includes(`.b-name.nm-${i} { color: var(--nm-${i}); }`), `.nm-${i} rule missing`);
// The line under a name (job title / department), the DM header sub-line and the Group info rows share one ink: >= 4.5:1 for 11px text.
// Light: its own colour (--ink-3 is 2.7:1 on the grey bubble); dark: --ink-2 (#a9b0b7 in core/tokens.css and shell/v6.css).
const jobLight = (css.match(/:root\s*\{\s*--job-ink:\s*(#[0-9a-fA-F]{6})/) || [])[1];
assert.ok(jobLight, '--job-ink missing in :root');
assert.match(css, /\[data-theme="dark"\]\s*\{\s*--job-ink:\s*var\(--ink-2\)/, 'dark --job-ink must be --ink-2');
for (const bg of [...LIGHT_BG, '#F5F5F7', '#FFFFFF']) assert.ok(ratio(jobLight, bg) >= 4.5, `light --job-ink ${jobLight} on ${bg}: ${ratio(jobLight, bg).toFixed(2)}:1 < 4.5:1`);
for (const bg of DARK_BG) assert.ok(ratio('#a9b0b7', bg) >= 4.5, `dark --ink-2 on ${bg}: ${ratio('#a9b0b7', bg).toFixed(2)}:1 < 4.5:1`);
// The photo rule must stay scoped to a message row's own photo: ThreadPanel renders its reply rows (.msg.recv.thread-reply, with a .msg-avatar)
// INSIDE the row, and an unscoped `.chat-area .msg.recv .msg-avatar { align-self: flex-start }` moved their photos from bottom to top (review of #74).
const stripped = css.replace(/\/\*[\s\S]*?\*\//g, '');
assert.ok(!/\.chat-area \.msg\.recv \.msg-avatar/.test(stripped), 'unscoped .msg.recv .msg-avatar rule would hit thread reply photos');
assert.ok(stripped.includes('.chat-area .messages > .msg.recv > .msg-inner > .msg-avatar { align-self: flex-start;'), 'run photo rule must target only the row photo');
// Nothing in the file may animate, blur or filter: the message list must scroll at a steady 60 fps.
assert.ok(!/backdrop-filter|animation|transition|filter\s*:/.test(css.replace(/\/\*[\s\S]*?\*\//g, '')), 'message-runs.css must not use backdrop-filter, animation, transition or filter');
console.log('ok   chat message-run name colours and job line: contrast >= 4.5:1 per theme');
