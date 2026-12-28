// The Hub uploads (BIGIS 68): pick, drag & drop and paste files into a zone, upload each with progress (XHR), and
// report to .NET (HubUploads). The browser owns the File objects; .NET only sees name, size, progress and the result.
// Files over 100 MB are refused here before any byte is sent (the server refuses them too).
//
//   ipopHubUpload.register(zoneId, dotnet, url, token)   url = /api/hub/topics/{id}/files or /api/hub/files
//   ipopHubUpload.update(zoneId, url, token) · pick(zoneId, media) · cancel(zoneId, key) · unregister(zoneId)
window.ipopHubUpload = (() => {
  const MAX = 100 * 1024 * 1024;
  const zones = new Map();
  let seq = 0;
  const hasFiles = e => !!(e.dataTransfer && [...(e.dataTransfer.types || [])].includes('Files'));
  // Rounded up to one decimal, so a file just over the limit never reads "100 MB, over the 100 MB limit".
  const mb = n => (Math.ceil(n / 1024 / 1024 * 10) / 10).toFixed(1);

  // A pasted screenshot arrives as "image.png": name it after the moment instead ("Screenshot 2026-12-15 142210.png").
  function niceName(f, how) {
    if (how !== 'pasted' || (f.name && !/^image\.(png|jpe?g|gif|webp)$/i.test(f.name))) return f.name || 'file';
    const d = new Date(), p = n => String(n).padStart(2, '0');
    const ext = ((f.type || 'image/png').split('/')[1] || 'png').replace('jpeg', 'jpg');
    return `Screenshot ${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())} ${p(d.getHours())}${p(d.getMinutes())}${p(d.getSeconds())}.${ext}`;
  }

  function add(z, files, how) {
    [...files].filter(Boolean).forEach(f => {
      const key = 'u' + (++seq);
      const isImg = /^image\//.test(f.type) && !/svg/.test(f.type);
      const info = { key, name: niceName(f, how), size: f.size, type: f.type || '', thumb: isImg ? URL.createObjectURL(f) : null, how, error: null };
      if (f.size > MAX) info.error = `${mb(f.size)} MB, over the 100 MB limit`;
      else if (f.size === 0) info.error = 'This file is empty';
      z.dotnet.invokeMethodAsync('OnFileAdded', info).catch(() => {});
      if (!info.error) send(z, key, f, info.name);
    });
  }

  function send(z, key, file, name) {
    const xhr = new XMLHttpRequest();
    z.xhrs.set(key, xhr);
    const form = new FormData();
    form.append('file', file, name);
    xhr.open('POST', z.url);
    if (z.token) xhr.setRequestHeader('Authorization', 'Bearer ' + z.token);
    let last = 0;
    xhr.upload.onprogress = e => {
      const now = Date.now();
      if (e.lengthComputable && (now - last > 120 || e.loaded === e.total)) {
        last = now;
        z.dotnet.invokeMethodAsync('OnFileProgress', key, e.loaded, e.total).catch(() => {});
      }
    };
    xhr.onload = () => {
      z.xhrs.delete(key);
      let body = null;
      try { body = JSON.parse(xhr.responseText); } catch { }
      if (xhr.status >= 200 && xhr.status < 300 && body) z.dotnet.invokeMethodAsync('OnFileDone', key, body).catch(() => {});
      else z.dotnet.invokeMethodAsync('OnFileFailed', key, (body && body.message) ||
        (xhr.status === 401 ? 'Your sign-in expired. Remove it and try again.' : xhr.status === 413 ? 'Over the 100 MB limit' : 'Upload failed. Remove it and try again.')).catch(() => {});
    };
    xhr.onerror = () => { z.xhrs.delete(key); z.dotnet.invokeMethodAsync('OnFileFailed', key, 'Upload failed. Check the connection.').catch(() => {}); };
    xhr.send(form);
  }

  function clipboardFiles(e) {
    const items = (e.clipboardData && e.clipboardData.items) || [];
    return [...items].filter(i => i.kind === 'file').map(i => i.getAsFile()).filter(Boolean);
  }

  function bind(z) {
    const el = document.getElementById(z.id);
    if (!el || z.el === el) return;
    unbindEl(z);
    z.el = el;
    let depth = 0;
    z.on = {
      dragenter: e => { if (!hasFiles(e)) return; e.preventDefault(); if (++depth === 1) el.classList.add('hb-dragging'); },
      dragover: e => { if (!hasFiles(e)) return; e.preventDefault(); e.dataTransfer.dropEffect = 'copy'; },
      dragleave: e => { if (!hasFiles(e)) return; if (--depth <= 0) { depth = 0; el.classList.remove('hb-dragging'); } },
      drop: e => {
        if (!hasFiles(e)) return;
        e.preventDefault(); e.stopPropagation();
        depth = 0; el.classList.remove('hb-dragging');
        if (z.url) add(z, e.dataTransfer.files, 'dropped');
        else z.dotnet.invokeMethodAsync('OnFileFailedAll', 'Files can’t be added right now. Try again in a moment.').catch(() => {});
      },
      paste: e => {
        const files = clipboardFiles(e);
        if (!files.length || !z.url) return;
        // Copying cells from Excel or text from Word puts text AND a picture of it on the clipboard: paste the text
        // as usual and only take the file when there is no text (a screenshot, a copied file).
        const text = e.clipboardData && e.clipboardData.getData('text/plain');
        if (text && text.trim().length) return;
        e.preventDefault();
        add(z, files, 'pasted');
      },
    };
    Object.entries(z.on).forEach(([k, fn]) => el.addEventListener(k, fn));
  }

  function unbindEl(z) {
    if (z.el && z.on) Object.entries(z.on).forEach(([k, fn]) => z.el.removeEventListener(k, fn));
    if (z.el) z.el.classList.remove('hb-dragging');
    z.el = null;
  }

  return {
    register(id, dotnet, url, token) {
      this.unregister(id);
      const z = { id, dotnet, url, token, xhrs: new Map(), el: null, on: null };
      zones.set(id, z);
      bind(z);
    },
    // Called after renders too: the zone element can be re-created when the topic changes.
    update(id, url, token) { const z = zones.get(id); if (!z) return; z.url = url; z.token = token; bind(z); },
    pick(id, media) {
      const z = zones.get(id);
      if (!z) return;
      const input = document.createElement('input');
      input.type = 'file'; input.multiple = true;
      if (media) input.accept = 'image/*,video/*';
      input.onchange = () => { add(z, input.files, 'picked'); input.remove(); };
      input.style.display = 'none';
      document.body.appendChild(input);
      input.click();
    },
    cancel(id, key) { const z = zones.get(id); const x = z && z.xhrs.get(key); if (x) { x.abort(); z.xhrs.delete(key); } },
    revoke(url) { if (url && url.startsWith('blob:')) URL.revokeObjectURL(url); },
    unregister(id) {
      const z = zones.get(id);
      if (!z) return;
      z.xhrs.forEach(x => x.abort());
      unbindEl(z);
      zones.delete(id);
    }
  };
})();
