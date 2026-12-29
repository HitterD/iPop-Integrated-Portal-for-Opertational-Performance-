// Meeting chat: what Blazor cannot do itself. Checks the relayed messages, keeps the chosen picture files (button, paste,
// drag and drop), uploads them with progress, and gives the composer its keys, height and the phone's long press.
(function () {
  const TYPES = ['image/jpeg', 'image/png', 'image/webp', 'image/gif'], MAX_FILES = 5, MAX_BYTES = 10 * 1024 * 1024;
  const GUID = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i;
  const isId = v => typeof v === 'string' && GUID.test(v);
  const isSize = v => Number.isInteger(v) && v > 0 && v < 100000;

  function read(payload) {
    if (!ArrayBuffer.isView(payload) || payload.byteLength > 16_384) return null;
    try { return JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(payload)); } catch { return null; }
  }

  // Whitelist fields before crossing the .NET interop boundary.
  function parse(payload) {
    const m = read(payload);
    if (!m || Array.isArray(m) || !isId(m.id) || !isId(m.userId) ||
        typeof m.name !== 'string' || m.name.length > 256 ||
        typeof m.text !== 'string' || !m.text.trim() || m.text.length > 2000 ||
        typeof m.sentAt !== 'string' || m.sentAt.length > 64 ||
        !/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2})$/.test(m.sentAt) || !Number.isFinite(Date.parse(m.sentAt)) ||
        !['text', 'system'].includes(m.kind)) return null;
    const line = { id: m.id, userId: m.userId, name: m.name, text: m.text, sentAt: m.sentAt, kind: m.kind };
    if (m.kind !== 'text' || !Array.isArray(m.images) || !m.images.length || m.images.length > MAX_FILES) return line;
    if (!m.images.every(i => i && isId(i.id) && TYPES.includes(i.mime) && isSize(i.width) && isSize(i.height))) return line;
    line.textIsNote = m.textIsNote === true;
    line.images = m.images.map(i => ({ id: i.id, name: typeof i.name === 'string' ? i.name.slice(0, 200) : '', mime: i.mime,
      size: Number.isSafeInteger(i.size) && i.size > 0 ? i.size : 0, width: i.width, height: i.height }));
    return line;
  }
  function parseDeleted(payload) { const m = read(payload); return m && isId(m.id) ? m.id : null; }

  /** Which files may be added next to `have` chosen ones, and why the others not. */
  function sort(files, have) {
    const ok = [], refused = [];
    let over = 0;
    for (const f of files) {
      const name = f.name || 'Image';
      if (!TYPES.includes(f.type)) refused.push({ name, reason: 'can’t be sent. Use JPG, PNG, WebP or GIF.' });
      else if (f.size > MAX_BYTES) refused.push({ name, reason: `is ${(Math.ceil(f.size / 104857.6) / 10).toFixed(1)} MB. The limit is 10 MB per image.` });
      else if (have + ok.length >= MAX_FILES) over++;
      else ok.push(f);
    }
    if (over) refused.push({ name: `${MAX_FILES} images at a time.`, reason: `${over} not added.` });
    return { ok, refused };
  }

  if (typeof module !== 'undefined') { module.exports = { parse, parseDeleted, sort }; return; }

  const files = new Map();      // pick id → { file, url }
  const uploads = new Map();    // message id → XMLHttpRequest
  let panel = null;             // the open chat panel: { root, ref, phone, picked, off }

  const measure = url => new Promise(done => {
    const img = new Image();
    img.onload = () => done({ width: img.naturalWidth, height: img.naturalHeight });
    img.onerror = () => done(null);
    img.src = url;
  });

  let adding = Promise.resolve();
  function add(list) {
    const chosen = [...list];
    if (chosen.length) adding = adding.then(() => addNow(chosen)).catch(() => {});
    return adding;
  }
  async function addNow(chosen) {
    const p = panel;
    if (!p) return;
    const { ok, refused } = sort(chosen, await p.ref.invokeMethodAsync('ChatPickCount'));
    const picked = [];
    for (const file of ok) {
      const url = URL.createObjectURL(file), size = await measure(url);
      if (!size) { URL.revokeObjectURL(url); refused.push({ name: file.name || 'Image', reason: 'can’t be opened as a picture.' }); continue; }
      const id = crypto.randomUUID ? crypto.randomUUID() : 'p' + Date.now() + Math.random().toString(16).slice(2);
      files.set(id, { file, url });
      picked.push({ id, name: file.name || 'Image', url, ...size, type: file.type, size: file.size });
    }
    if (panel !== p) { release(picked.map(x => x.id)); return; }
    await p.ref.invokeMethodAsync('OnChatPicked', picked, refused);
    if (!p.phone) input(p.root)?.focus();
  }

  const input = root => root.querySelector('textarea.mr-in');
  function grow(root) {
    const t = root && input(root);
    if (!t) return;
    t.style.height = 'auto';
    t.style.height = t.scrollHeight + 'px';   // css max-height stops it at five lines
  }

  const hasFiles = e => [...(e.dataTransfer?.types || [])].includes('Files');
  const filesOf = data => {
    const items = [...(data?.items || [])].filter(i => i.kind === 'file').map(i => i.getAsFile()).filter(Boolean);
    return items.length ? items : [...(data?.files || [])];
  };

  function bind(root, ref, phone) {
    unbind();
    if (!root) return;
    const stop = new AbortController(), on = (el, type, fn, capture) => el.addEventListener(type, fn, { signal: stop.signal, capture: !!capture });
    panel = { root, ref, phone, off: () => stop.abort() };

    on(root, 'keydown', e => {
      if (e.target !== input(root) || e.key !== 'Enter' || e.shiftKey || e.isComposing || phone) return;
      e.preventDefault();
      ref.invokeMethodAsync('OnChatEnter', e.target.value).catch(() => {});
    });
    on(root, 'input', e => { if (e.target === input(root)) grow(root); });
    on(root, 'change', e => {
      if (e.target.type !== 'file') return;
      add(e.target.files);
      e.target.value = '';      // the same file can be chosen again
    });

    // Anywhere in the meeting: a file let go beside the panel must not replace the page (and end the meeting).
    const meet = root.closest('.mr-meet') || root;
    const over = yes => root.classList.toggle('mc-over', yes);
    on(meet, 'dragover', e => {
      if (!hasFiles(e)) return;
      e.preventDefault();
      const here = root.contains(e.target);
      e.dataTransfer.dropEffect = here ? 'copy' : 'none';
      over(here);
    });
    on(meet, 'dragleave', e => { if (!meet.contains(e.relatedTarget)) over(false); });
    on(meet, 'drop', e => {
      if (!hasFiles(e)) return;
      e.preventDefault(); over(false);
      if (root.contains(e.target)) add(filesOf(e.dataTransfer));
    });
    on(document, 'paste', e => {
      if (!root.offsetParent && !root.getClientRects().length) return;      // minimized
      if (e.target !== document.body && !meet.contains(e.target)) return;
      // Office puts a picture of copied text next to the text: that stays text.
      if ([...(e.clipboardData?.types || [])].includes('text/plain')) return;
      const list = filesOf(e.clipboardData);
      if (!list.length) return;
      e.preventDefault(); add(list);
    });
    grow(root);
  }
  function unbind() { panel?.off(); panel = null; }

  /** Long press on a message that can be deleted (phones). */
  function hold(root, ref) {
    if (!root || root._mcHold) return;
    root._mcHold = true;
    let timer = 0, x = 0, y = 0;
    const cancel = () => clearTimeout(timer);
    root.addEventListener('pointerdown', e => {
      cancel();
      const line = e.target.closest('[data-mc-hold]');
      if (!line || e.target.closest('.mc-menu')) return;
      x = e.clientX; y = e.clientY;
      timer = setTimeout(() => {
        // The finger lifts on the picture: that click must not open it.
        const swallow = ev => { ev.stopPropagation(); ev.preventDefault(); };
        document.addEventListener('click', swallow, { capture: true, once: true });
        document.addEventListener('pointerup', () => setTimeout(() => document.removeEventListener('click', swallow, true), 60), { once: true });
        navigator.vibrate?.(10);
        ref.invokeMethodAsync('OnHold', line.dataset.mcHold)
          .then(() => requestAnimationFrame(() => root.querySelector('.mc-menu')?.scrollIntoView({ block: 'nearest' }))).catch(() => {});
      }, 450);
    });
    root.addEventListener('pointermove', e => { if (Math.hypot(e.clientX - x, e.clientY - y) > 10) cancel(); });
    for (const type of ['pointerup', 'pointercancel', 'scroll']) root.addEventListener(type, cancel, { passive: true });
    root.addEventListener('contextmenu', e => { if (e.target.closest('[data-mc-hold]')) e.preventDefault(); });
  }

  /** One message with its pictures. Status 0 = the server was not reached, -1 = cancelled. */
  function send(id, url, token, text, picks, ref) {
    return new Promise(done => {
      const form = new FormData();
      form.append('id', id);
      if (text) form.append('text', text);
      for (const p of picks) { const f = files.get(p); if (f) form.append('files', f.file, f.file.name || 'image'); }
      const xhr = new XMLHttpRequest();
      uploads.set(id, xhr);
      const end = (status, body) => { if (uploads.get(id) === xhr) uploads.delete(id); done({ status, body }); };
      let shown = 0;
      xhr.upload.onprogress = e => {
        const pct = e.lengthComputable ? Math.min(99, Math.floor(e.loaded / e.total * 100)) : 0;
        if (pct < shown + 4) return;
        shown = pct;
        ref.invokeMethodAsync('OnChatProgress', id, pct).catch(() => {});
      };
      xhr.onload = () => end(xhr.status, xhr.responseText);
      xhr.onerror = xhr.ontimeout = () => end(0, null);
      xhr.onabort = () => end(-1, null);
      xhr.open('POST', url);
      if (token) xhr.setRequestHeader('Authorization', 'Bearer ' + token);
      xhr.send(form);
    });
  }
  function cancel(id) { uploads.get(id)?.abort(); }
  /** The files are not needed any more. */
  function release(ids) { for (const id of ids) { const f = files.get(id); if (f) URL.revokeObjectURL(f.url); files.delete(id); } }
  /** The file goes, its preview address lives on (the sent picture shows it). */
  function forget(ids) { for (const id of ids) files.delete(id); }
  const pick = root => root?.querySelector('input[type="file"]')?.click();

  window.ipopMeetingChat = { parse, parseDeleted, bind, unbind, hold, grow, pick, send, cancel, release, forget };
})();
