// Files page (Finder layout): keyboard, drag & drop, uploads with byte progress.
// Loaded as an ES module by Files.razor. One page instance at a time, so module state is fine.
//
// Rows carry data-fx-item="<path>"; anything that accepts a drop (folder rows, sidebar shares
// and sites) carries data-drop-server + data-drop-path. Internal drags move/copy on the NAS,
// external (desktop) drags upload into the drop target.

const INTERNAL = "application/x-ipop-files";
let s = null;

const typing = el => !!el && (el.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(el.tagName));
// The site status popover counts as an overlay too: keys must not act on the list behind it.
const overlayOpen = () => !!document.querySelector(".modal-backdrop, .ctx-menu-backdrop, .drawer.on, .p62-pop");
// Letters select by name unless the focus is on a control outside Files (the shell's nav, a menu, a dialog). The shell
// focuses the page heading after a navigation; that is not a control, so typing still works there.
const onFiles = t => !t || (s && s.root.contains(t)) || !t.closest?.("button, a[href], select, [role=button], [role=menuitem], [role=tab], [role=dialog], [role=menu], summary");
const previewOpen = () => !!document.querySelector(".fx-ql");

export function attach(root, dotnet) {
  detach();
  s = { root, dotnet, xhr: null, cancelled: false, dragOver: null };

  s.onKey = e => {
    if (!s || !document.body.contains(s.root)) return;
    const mod = e.ctrlKey || e.metaKey;
    // Search focus works from anywhere on the page.
    if ((mod && e.key.toLowerCase() === "f") || (e.key === "/" && !typing(e.target))) {
      const box = s.root.querySelector("[data-fx-search]");
      if (box) { e.preventDefault(); box.focus(); box.select(); }
      return;
    }
    if (typing(e.target)) {
      if (e.key === "Escape" && e.target.matches("[data-fx-search]")) { e.preventDefault(); dotnet.invokeMethodAsync("OnKey", "Escape", false, false, 1); e.target.blur(); }
      return;
    }
    // Quick Look: Space or Esc closes it again, like Finder.
    if (previewOpen()) { if (e.key === " " || e.key === "Escape") { e.preventDefault(); dotnet.invokeMethodAsync("OnKey", " ", false, false, 1); } return; }
    if (overlayOpen()) return;
    const handled = ["ArrowUp", "ArrowDown", "ArrowLeft", "ArrowRight", "Enter", " ", "Delete", "F2", "Escape", "Home", "End"];
    const k = e.key;
    // Backspace and Alt+Up go to the enclosing folder; Alt+Left / Alt+Right walk the history (U-5).
    const isUp = (k === "Backspace" && !mod) || (e.altKey && k === "ArrowUp");
    const isBack = e.altKey && k === "ArrowLeft";
    const isFwd = e.altKey && k === "ArrowRight";
    // Type-to-select: letters typed quickly jump to the first name that starts with them.
    if (!mod && !e.altKey && k.length === 1 && (k !== " " || s.typed) && onFiles(e.target)) {
      e.preventDefault();
      clearTimeout(s.typeTimer);
      s.typed = (s.typed || "") + k;
      s.typeTimer = setTimeout(() => { if (s) s.typed = ""; }, 900);
      dotnet.invokeMethodAsync("OnTypeSelect", s.typed);
      return;
    }
    if (!(handled.includes(k) || isUp || isBack || isFwd || (mod && ["a", "i", "o", "c", "x", "v"].includes(k.toLowerCase())))) return;
    // Ctrl+C with text selected on the page copies that text, as everywhere else.
    if (mod && k.toLowerCase() === "c" && String(window.getSelection?.() || "").length > 0) return;
    e.preventDefault();
    const key = isUp ? "Up" : isBack ? "Back" : isFwd ? "Forward" : (mod && k.length === 1 ? k.toLowerCase() : k);
    dotnet.invokeMethodAsync("OnKey", key, mod, e.shiftKey, columns());
  };

  s.onDragStart = e => {
    const row = e.target.closest && e.target.closest("[data-fx-item]");
    if (!row || !s.root.contains(row)) return;
    e.dataTransfer.setData(INTERNAL, row.dataset.fxItem);
    e.dataTransfer.setData("text/plain", row.dataset.fxItem);
    e.dataTransfer.effectAllowed = "copyMove";
    row.classList.add("fx-dragging");
    dotnet.invokeMethodAsync("OnDragStart", row.dataset.fxItem);
  };
  s.onDragEnd = e => {
    const row = e.target.closest && e.target.closest("[data-fx-item]");
    if (row) row.classList.remove("fx-dragging");
    clearDrop();
  };
  s.onDragOver = e => {
    const types = Array.from(e.dataTransfer?.types || []);
    const internal = types.includes(INTERNAL);
    const external = types.includes("Files");
    if (!internal && !external) return;
    let target = e.target.closest && e.target.closest("[data-drop-path]");
    // A folder can't be dropped onto itself; external files fall back to the open folder.
    if (target && internal && target.dataset.fxItem && target.classList.contains("fx-dragging")) target = null;
    if (!target && external) target = s.root.querySelector("[data-fx-dropzone]");
    if (!target || target.dataset.dropPath === "") { clearDrop(); return; }
    e.preventDefault();
    e.dataTransfer.dropEffect = internal && (e.ctrlKey || e.altKey) ? "copy" : internal ? "move" : "copy";
    if (s.dragOver !== target) { clearDrop(); s.dragOver = target; target.classList.add("fx-drop"); }
  };
  s.onDragLeave = e => {
    if (s.dragOver && !s.dragOver.contains(e.relatedTarget)) clearDrop();
  };
  s.onDrop = e => {
    const target = s.dragOver;
    clearDrop();
    if (!target) return;
    e.preventDefault();
    const destServer = target.dataset.dropServer || "";
    const destPath = target.dataset.dropPath || "";
    const src = e.dataTransfer.getData(INTERNAL);
    if (src) {
      dotnet.invokeMethodAsync("OnDropItems", src, destServer, destPath, e.ctrlKey || e.altKey);
    } else if (e.dataTransfer.files?.length) {
      upload(Array.from(e.dataTransfer.files), destServer, destPath);
    }
  };
  // #12: the open folder (data-fx-dropzone) uses the shared drop target from micro.js. Registered on
  // the first file drag (capture phase, before the zone's own dragenter) so a re-rendered zone is
  // picked up too; CSS only shows it while files.js has accepted the folder as the target (.fx-drop).
  s.onDragEnterCap = e => {
    if (!window.ipopMicro || !Array.from(e.dataTransfer?.types || []).includes("Files")) return;
    const zone = s.root.querySelector("[data-fx-dropzone]");
    if (zone) ipopMicro.registerDrop(zone, "Drop to upload here", "Files go into the open folder");
  };
  s.onPick = e => {
    const input = e.target;
    if (!input.matches || !input.matches("[data-fx-upload]")) return;
    const files = Array.from(input.files || []);
    input.value = "";
    if (files.length) upload(files, "", "");
  };

  s.onDown = e => lassoDown(e);
  s.onGrip = e => gripDown(e);
  document.addEventListener("keydown", s.onKey);
  s.onNav = e => navigating(e);
  for (const t of ["dblclick", "keydown", "click"]) document.addEventListener(t, s.onNav, { capture: true, passive: true });
  root.addEventListener("mousedown", s.onGrip, true);
  root.addEventListener("mousedown", s.onDown);
  applyWidths();
  watchGrid();
  watchIcons();
  root.addEventListener("dragenter", s.onDragEnterCap, true);
  root.addEventListener("dragstart", s.onDragStart);
  root.addEventListener("dragend", s.onDragEnd);
  root.addEventListener("dragover", s.onDragOver);
  root.addEventListener("dragleave", s.onDragLeave);
  root.addEventListener("drop", s.onDrop);
  root.addEventListener("change", s.onPick);
  // Touch layouts open on tap instead of select-then-double-click.
  return !!window.ipop?.mobile?.isMobile() || window.matchMedia("(pointer: coarse)").matches;
}

export function detach() {
  if (!s) return;
  document.removeEventListener("keydown", s.onKey);
  for (const t of ["dblclick", "keydown", "click"]) document.removeEventListener(t, s.onNav, { capture: true });
  clearTimeout(s.unfreeze);
  s.trackedBox?.removeEventListener("scroll", s.onScrolled);
  s.root.removeEventListener("mousedown", s.onGrip, true);
  s.root.removeEventListener("mousedown", s.onDown);
  s.gridObs?.disconnect();
  s.iconObs?.disconnect();
  endLasso(false);
  s.root.removeEventListener("dragenter", s.onDragEnterCap, true);
  s.root.removeEventListener("dragstart", s.onDragStart);
  s.root.removeEventListener("dragend", s.onDragEnd);
  s.root.removeEventListener("dragover", s.onDragOver);
  s.root.removeEventListener("dragleave", s.onDragLeave);
  s.root.removeEventListener("drop", s.onDrop);
  s.root.removeEventListener("change", s.onPick);
  cancelUpload();
  s = null;
}

export function pickFiles(source) {
  const selector = ["camera", "photos", "files"].includes(source)
    ? `[data-fx-upload][data-picker="${source}"]` : "[data-fx-upload]";
  s?.root.querySelector(selector)?.click();
}

export function focusSearch() {
  const box = s?.root.querySelector("[data-fx-search]");
  if (box) { box.focus(); box.select(); }
}

/** Scrolls line `index` of the (virtualised) list into view; in icon view a line holds `cols` tiles. */
export function revealIndex(index, cols) {
  const box = s?.root.querySelector("[data-fx-content]");
  const rows = box?.querySelector("[data-fx-rows]");
  if (!box || !rows) return;
  const grid = rows.hasAttribute("data-fx-grid");
  const h = grid ? 128 : 32;
  const line = grid ? Math.floor(index / Math.max(1, cols)) : index;
  const top = rows.getBoundingClientRect().top - box.getBoundingClientRect().top + box.scrollTop + line * h;
  const head = grid ? 0 : (box.querySelector(".fx-head")?.offsetHeight || 0);
  if (top - head < box.scrollTop) box.scrollTop = top - head;
  else if (top + h > box.scrollTop + box.clientHeight) box.scrollTop = top + h - box.clientHeight;
}

// ── Scroll per folder: Back, Forward and Up return to where the list was (PR #39 review) ──────

const scrollBox = () => s?.root.querySelector("[data-fx-content]");

/**
 * The page now shows folder `key`. Remember where the previous folder was scrolled to; then either return to where this
 * folder was last left (`restore`, after Back/Forward/Up) or start at the top. Virtualize may need a frame or two to make
 * the list tall enough, so the restore retries for a moment.
 */
// Where the person left the list. Every scroll of the list is noted, until something starts opening another folder
// (a double-click, Enter, Backspace, Alt+arrow, a click on a breadcrumb, a share or Back/Forward). From then on the
// page's own scrolls (a reveal, Virtualize resizing its spacers) are ignored, so they never become the saved spot:
// they used to land Back about one screen too high (PR #39 re-review: 9,600 restored as 8,909).
function trackScroll() {
  const box = scrollBox();
  if (!box || box === s.trackedBox) return;
  s.trackedBox?.removeEventListener("scroll", s.onScrolled);
  s.trackedBox = box;
  s.onScrolled = () => { if (s && !s.left && !s.frozen) s.userTop = box.scrollTop; };
  box.addEventListener("scroll", s.onScrolled, { passive: true });
}
function navigating(e) {
  if (!s) return;
  const leaving = e.type === "dblclick" ? s.root.contains(e.target)
    : e.type === "keydown" ? e.key === "Enter" || e.key === "Backspace" || (e.altKey && e.key.startsWith("Arrow"))
    : !!e.target.closest?.(".p62-crumbs button, .fx-nav button, .fx-side button, .ctx-menu button");
  if (!leaving) return;
  trackScroll();
  s.frozen = true;
  clearTimeout(s.unfreeze);
  // Nothing opened after all (Enter on a file opens Quick Look): note scrolls again.
  s.unfreeze = setTimeout(() => { if (s) s.frozen = false; }, 3000);
}

export function folderLeaving() {
  if (!s?.shownKey || s.left) return;
  s.scrolls ??= new Map();
  trackScroll();
  s.scrolls.set(s.shownKey, s.userTop ?? scrollBox()?.scrollTop ?? 0);
  s.left = true;
}

export function folderShown(key, restore) {
  if (!s) return;
  s.scrolls ??= new Map();
  folderLeaving();
  s.left = false;
  s.frozen = false;
  clearTimeout(s.unfreeze);
  s.shownKey = key;
  trackScroll();
  const box = scrollBox();
  if (!box) return;
  const want = restore ? (s.scrolls.get(key) || 0) : 0;
  s.userTop = want;
  const t0 = performance.now();
  // Hold the position for a moment while Virtualize settles (rows still arriving, spacers resized), unless the
  // person scrolls or presses a key meanwhile.
  let touched = false;
  const stop = () => { touched = true; };
  window.addEventListener("wheel", stop, { once: true, passive: true });
  window.addEventListener("keydown", stop, { once: true });
  window.addEventListener("mousedown", stop, { once: true });
  const go = () => {
    const b = scrollBox();
    if (!b || s?.shownKey !== key || touched) return;
    if (Math.abs(b.scrollTop - want) > 2) b.scrollTop = want;
    if (performance.now() - t0 < 1200) requestAnimationFrame(go);
    else { window.removeEventListener("wheel", stop); window.removeEventListener("keydown", stop); window.removeEventListener("mousedown", stop); }
  };
  go();
}

/** The focused control's box [left, top, right, bottom]: menus opened from the keyboard sit under it. */
export function activeRect() {
  const r = (document.activeElement || document.body).getBoundingClientRect();
  return [r.left, r.top, r.right, r.bottom];
}

/** A site's status dot in the sidebar, for its popover. */
export function statusRect(site) {
  const el = s?.root.querySelector(`[data-stat="${CSS.escape(site)}"]`);
  const r = el ? el.getBoundingClientRect() : { left: 0, top: 0, right: 0, bottom: 0 };
  return [r.left, r.top, r.right, r.bottom, window.innerHeight];
}

/** The status popover takes the focus when it opens (its first button), so Esc and Tab work inside it. */
export function focusPopover() {
  requestAnimationFrame(() => document.querySelector(".p62-pop button")?.focus());
}

export function cancelUpload() {
  if (!s) return;
  s.cancelled = true;
  try { s.xhr?.abort(); } catch { /* already done */ }
}

// ── Micro-interactions ──────────────────────────────────────────────────────────────────────

/** #9: rows leaving the folder (delete, move, restore) slide out before the listing updates. */
export function leaveItems(keys) {
  const m = window.ipopMicro;
  if (!s || !m || !keys?.length) return;
  const want = new Set(keys);
  const rows = Array.from(s.root.querySelectorAll("[data-fx-item]")).filter(el => want.has(el.dataset.fxItem));
  return Promise.all(rows.map(el => m.leave(el)));
}

/** #40: an image opened from a grid tile grows out of that tile once it has loaded. */
export function zoomPreview(key) {
  const m = window.ipopMicro;
  if (!s || !m || m.reduced()) return;
  const tile = Array.from(s.root.querySelectorAll(".fx-grid [data-fx-item]")).find(el => el.dataset.fxItem === key);
  if (!tile) return;
  const from = tile.querySelector(".fx-icon") || tile;
  const t0 = performance.now();
  const wait = () => {
    if (!document.querySelector(".fx-ql") || performance.now() - t0 > 15000) return;
    const img = document.querySelector(".fx-ql .fx-ql-img");
    if (!img) { setTimeout(wait, 60); return; }
    const go = () => m.zoomFrom(from, img);
    if (img.complete && img.naturalWidth) go(); else img.addEventListener("load", go, { once: true });
  };
  wait();
}

// ── Lasso (U-5) ─────────────────────────────────────────────────────────────────────────────
// Starts on empty space, or on a list row away from its icon and name (those start a drag, like Finder).
// List rows are 32 px lines, so the covered lines are worked out from the rectangle alone: rows scrolled
// out of the DOM by virtualisation are still picked. Icon view checks the tiles on screen.

function lassoDown(e) {
  if (!s || e.button !== 0 || isMobileNow()) return;
  const box = e.target.closest?.("[data-fx-content]");
  if (!box || !s.root.contains(box)) return;
  if (e.target.closest("button, a, input, textarea, select, .fx-head, .fx-empty, .p62-group, iframe")) return;
  const grid = !!box.querySelector("[data-fx-grid]");
  const item = e.target.closest("[data-fx-item]");
  if (item && (grid || e.target.closest(".fx-icon, .fx-name"))) return;
  e.preventDefault();   // no native drag or text selection from here
  const b = box.getBoundingClientRect();
  s.lasso = { box, grid, x0: e.clientX - b.left + box.scrollLeft, y0: e.clientY - b.top + box.scrollTop, cx: e.clientX, cy: e.clientY,
    add: e.ctrlKey || e.metaKey || e.shiftKey, started: false, el: null, last: "", raf: 0 };
  s.onLassoMove = ev => { if (s?.lasso) { s.lasso.cx = ev.clientX; s.lasso.cy = ev.clientY; lassoStep(); } };
  s.onLassoUp = () => endLasso(true);
  window.addEventListener("mousemove", s.onLassoMove);
  window.addEventListener("mouseup", s.onLassoUp);
}

function lassoStep() {
  const L = s.lasso;
  const b = L.box.getBoundingClientRect();
  const x = L.cx - b.left + L.box.scrollLeft, y = L.cy - b.top + L.box.scrollTop;
  if (!L.started) {
    if (Math.abs(x - L.x0) < 4 && Math.abs(y - L.y0) < 4) return;
    L.started = true;
    L.el = document.createElement("div");
    L.el.className = "p62-lasso";
    L.box.appendChild(L.el);
    s.dotnet.invokeMethodAsync("OnLassoStart", L.add);
  }
  const left = Math.min(x, L.x0), top = Math.min(y, L.y0), w = Math.abs(x - L.x0), h = Math.abs(y - L.y0);
  Object.assign(L.el.style, { left: left + "px", top: top + "px", width: w + "px", height: h + "px" });
  // Near the top or bottom edge the list scrolls on its own while the button is held.
  const edge = L.cy < b.top + 28 ? -12 : L.cy > b.bottom - 28 ? 12 : 0;
  if (edge && !L.raf) L.raf = requestAnimationFrame(() => { if (!s?.lasso) return; s.lasso.raf = 0; s.lasso.box.scrollTop += edge; lassoStep(); });
  let sig, args;
  if (!L.grid) {
    const rows = L.box.querySelector("[data-fx-rows]");
    if (!rows) return;
    const r0 = rows.getBoundingClientRect().top - b.top + L.box.scrollTop;
    const from = Math.max(0, Math.floor((top - r0) / 32)), to = Math.floor((top + h - r0) / 32);
    args = [from, top + h < r0 ? -1 : to, null];
  } else {
    const hit = [];
    for (const t of L.box.querySelectorAll("[data-fx-idx]")) {
      const r = t.getBoundingClientRect();
      const tl = r.left - b.left + L.box.scrollLeft, tt = r.top - b.top + L.box.scrollTop;
      if (tl < left + w && tl + r.width > left && tt < top + h && tt + r.height > top) hit.push(+t.dataset.fxIdx);
    }
    args = [0, -1, hit];
  }
  sig = JSON.stringify(args);
  if (sig !== L.last) { L.last = sig; s.dotnet.invokeMethodAsync("OnLasso", ...args); }
}

function endLasso(fire) {
  if (!s?.lasso) return;
  const L = s.lasso;
  s.lasso = null;
  window.removeEventListener("mousemove", s.onLassoMove);
  window.removeEventListener("mouseup", s.onLassoUp);
  if (L.raf) cancelAnimationFrame(L.raf);
  L.el?.remove();
  if (!fire || !L.started) return;
  // The click that ends the drag must not also select (or clear) a row.
  const eat = ev => { ev.stopPropagation(); ev.preventDefault(); };
  window.addEventListener("click", eat, { capture: true, once: true });
  setTimeout(() => window.removeEventListener("click", eat, { capture: true }), 0);
  s.dotnet.invokeMethodAsync("OnLassoEnd");
}

const isMobileNow = () => !!window.ipop?.mobile?.isMobile?.() || window.matchMedia("(pointer: coarse)").matches;

// ── Column widths (U-3), remembered in this browser ───────────────────────────────────────────

const WIDTHS = "ipop.files.widths";
function savedWidths() { try { return JSON.parse(localStorage.getItem(WIDTHS) || "{}") || {}; } catch { return {}; } }
function applyWidths() {
  if (!s) return;
  const w = savedWidths();
  for (const k of ["where", "date", "size", "kind", "owner", "created"]) {
    if (w[k]) s.root.style.setProperty("--w-" + k, w[k] + "px"); else s.root.style.removeProperty("--w-" + k);
  }
}
export function resetWidths() { localStorage.removeItem(WIDTHS); applyWidths(); }

function gripDown(e) {
  const grip = e.target.closest?.(".fx-grip");
  if (!grip || e.button !== 0) return;
  e.preventDefault(); e.stopPropagation();
  const col = grip.dataset.grip, cell = grip.parentElement;
  const x0 = e.clientX, w0 = cell.getBoundingClientRect().width;
  // Columns right of Name grow to the left: dragging the grip left widens the column.
  const move = ev => { const w = Math.round(Math.min(480, Math.max(56, w0 + (x0 - ev.clientX)))); s?.root.style.setProperty("--w-" + col, w + "px"); };
  const up = ev => {
    window.removeEventListener("mousemove", move, true); window.removeEventListener("mouseup", up, true);
    const v = parseInt(s?.root.style.getPropertyValue("--w-" + col) || "0", 10);
    if (v) { const all = savedWidths(); all[col] = v; localStorage.setItem(WIDTHS, JSON.stringify(all)); }
    const eat = c => { c.stopPropagation(); c.preventDefault(); };
    window.addEventListener("click", eat, { capture: true, once: true });
    setTimeout(() => window.removeEventListener("click", eat, { capture: true }), 0);
  };
  window.addEventListener("mousemove", move, true); window.addEventListener("mouseup", up, true);
}

// Virtualize draws rows on its own (on scroll) without a page render, and reuses row elements: a reused <i> gets a
// new data-lucide name, a new line brings new <i>s. Lucide must draw those too, or a PDF row keeps the folder icon it
// had before (PR #39 review). Watch the Files root and redraw icons in the next frame. ipop.icons() skips icons that
// are already right, and the SVGs it adds sit inside an <i>, which this ignores.
function watchIcons() {
  if (!("MutationObserver" in window) || !window.ipop?.icons) return;
  let queued = false;
  const run = () => { queued = false; if (s) window.ipop.icons(s.root); };
  s.iconObs = new MutationObserver(list => {
    if (queued) return;
    for (const m of list) {
      if (m.type === "attributes" || [...m.addedNodes].some(n => n.nodeType === 1 && !n.closest?.("i[data-lucide]") && (n.matches?.("i[data-lucide]") || n.querySelector?.("i[data-lucide]")))) {
        queued = true; requestAnimationFrame(run); return;
      }
    }
  });
  s.iconObs.observe(s.root, { subtree: true, childList: true, attributes: true, attributeFilter: ["data-lucide"] });
}

// Icon view is virtualised by line: the page needs to know how many tiles fit across.
function watchGrid() {
  if (!("ResizeObserver" in window)) return;
  const report = () => {
    const box = s?.root.querySelector("[data-fx-content]");
    if (!box) return;
    const n = Math.max(1, Math.floor((box.clientWidth - 16) / 116));
    if (n !== s.cols) { s.cols = n; s.dotnet.invokeMethodAsync("SetGridCols", n); }
  };
  s.gridObs = new ResizeObserver(report);
  const box = s.root.querySelector(".fx-body") || s.root;
  s.gridObs.observe(box);
  report();
}

function clearDrop() {
  if (s?.dragOver) s.dragOver.classList.remove("fx-drop");
  if (s) s.dragOver = null;
}

// Grid columns, so ArrowUp/Down can move a whole row in grid view.
function columns() {
  return s?.cols || 1;
}

// Sequential XHR uploads (fetch has no upload progress). The page hands out the endpoint and a
// bearer token per file so an access token that expires mid-batch is refreshed, not fatal.
// The page asks about every name that is already taken first (BeginUpload), then says which files to
// send and how each one treats a clash: "" (never overwrite), "replace" or "keep" (name (2).ext).
async function upload(files, destServer, destPath) {
  if (!s) return;
  const d = s.dotnet;
  const plan = await d.invokeMethodAsync("BeginUpload", files.map(f => f.name), files.map(f => f.size), files.map(f => f.lastModified), destServer, destPath);
  if (!plan) return;
  s.cancelled = false;
  for (let pos = 0; pos < plan.send.length; pos++) {
    if (!s || s.cancelled) break;
    const file = files[plan.send[pos]], mode = plan.modes[pos] || "";
    let res = await send(plan, file, pos, await d.invokeMethodAsync("UploadToken", false), mode);
    if (res.status === 401 && s && !s.cancelled) res = await send(plan, file, pos, await d.invokeMethodAsync("UploadToken", true), mode);
    if (!s) return;
    await d.invokeMethodAsync("UploadFileDone", pos, res.status >= 200 && res.status < 300, res.status, res.error || "");
  }
  if (s) await d.invokeMethodAsync("EndUpload", s.cancelled);
}

function send(plan, file, index, token, mode) {
  return new Promise(resolve => {
    const xhr = new XMLHttpRequest();
    s.xhr = xhr;
    xhr.open("POST", plan.url);
    if (token) xhr.setRequestHeader("Authorization", "Bearer " + token);
    let last = 0;
    xhr.upload.onprogress = e => {
      const now = performance.now();
      if (now - last < 120 && e.loaded < e.total) return;
      last = now;
      s?.dotnet.invokeMethodAsync("UploadProgress", index, e.loaded);
    };
    xhr.onload = () => {
      let error = "";
      try { error = JSON.parse(xhr.responseText || "{}").message || ""; } catch { /* not JSON */ }
      resolve({ status: xhr.status, error });
    };
    xhr.onerror = () => resolve({ status: 0, error: "Network error" });
    xhr.onabort = () => resolve({ status: 0, error: "Cancelled" });
    const form = new FormData();
    form.append("server", plan.server);
    form.append("path", plan.path);
    if (mode) form.append("conflict", mode);
    form.append("file", file, file.name);
    xhr.send(form);
  });
}
