// Mail: drop files on the reading pane and paste screenshots into the inline reply.
// Files reach the Blazor <InputFile> (.mqr-file-input) the same way the picker does: DataTransfer + a "change" event.
// Folders are refused by name (ipop.mailDroppedFolders) and reported by the upload (ipop._mailRejected).
window.ipopMailAttach = (() => {
  const hasFiles = e => !!(e.dataTransfer && [...(e.dataTransfer.types || [])].includes("Files"));
  let pending = null; // files dropped on the pane while no reply was open: handed over once it renders

  // Folders are refused by name; a drop that gave nothing at all still says so (a silent drop reads as "it is broken").
  const rejectedRows = (folders, unreadable) => [
    ...(folders || []).map(name => ({ name, size: 0, error: "Folders can't be attached. Zip it, then attach the zip." })),
    ...(unreadable ? [{ name: "Dropped files", size: 0, error: "Couldn't read what was dropped. Attach the files with the paperclip instead." }] : []),
  ];

  function deliver(input, files, folders, unreadable) {
    ipop._mailRejected = rejectedRows(folders, unreadable);
    if (!input || (!files.length && !ipop._mailRejected.length)) return false;
    try {
      const dt = new DataTransfer();
      files.forEach(f => dt.items.add(f));
      input.files = dt.files;
      input.dispatchEvent(new Event("change", { bubbles: true }));
      return true;
    } catch { return false; }
  }

  // The Windows Snipping Tool puts the image on items; its generic "image.png" becomes a dated name.
  function pastedFiles(e) {
    const items = e.clipboardData && e.clipboardData.items;
    const files = items && items.length
      ? [...items].filter(i => i.kind === "file").map(i => i.getAsFile()).filter(Boolean)
      : e.clipboardData && e.clipboardData.files ? [...e.clipboardData.files] : [];
    const d = new Date(), p = n => String(n).padStart(2, "0");
    const stamp = `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())} ${p(d.getHours())}${p(d.getMinutes())}${p(d.getSeconds())}`;
    return files.map((f, i) => /^image\.(png|jpe?g)$/i.test(f.name || "")
      ? new File([f], `Screenshot ${stamp}${files.length > 1 ? " (" + (i + 1) + ")" : ""}.${(f.type || "image/png").split("/")[1].replace("jpeg", "jpg")}`, { type: f.type })
      : f);
  }

  return {
    // The whole reading pane takes a drop. A reply that is already open receives the files itself (its own zone, deeper
    // in the pane); otherwise the page is asked to open one (OnPaneDrop) and the files follow once it exists.
    bindPane(pane, dotnet, title, hint) {
      if (typeof pane === "string") pane = document.querySelector(pane);
      if (!pane) return;
      window.ipopMicro && ipopMicro.registerDrop(pane, title, hint);
      if (pane._ipopPane) return;
      const onDrop = e => {
        if (!hasFiles(e) || (e.target.closest && e.target.closest(".mqr-e"))) return;
        e.preventDefault();
        e.stopPropagation();
        pane.classList.remove("mi-drag-over");
        let split = null;
        try { split = ipop.mailSplitDrop(e.dataTransfer); } catch (err) { console.warn("mail drop: the dropped items could not be read", err); }
        const { files, folders } = split || { files: [], folders: [] };
        const unreadable = !files.length && !folders.length;
        const input = pane.querySelector(".mqr-file-input");
        if (input) { deliver(input, files, folders, unreadable); return; }
        pending = { files, folders, unreadable };
        // If the page cannot open the reply, the files must not wait for some later reply to claim them.
        dotnet.invokeMethodAsync("OnPaneDrop").catch(() => { pending = null; });
        setTimeout(() => { pending = null; }, 15000);
      };
      const onOver = e => { if (hasFiles(e)) e.preventDefault(); };
      pane.addEventListener("drop", onDrop, true);
      pane.addEventListener("dragover", onOver, true);
      pane._ipopPane = { onDrop, onOver };
    },
    unbindPane(pane) {
      if (typeof pane === "string") pane = document.querySelector(pane);
      if (!pane || !pane._ipopPane) return;
      pane.removeEventListener("drop", pane._ipopPane.onDrop, true);
      pane.removeEventListener("dragover", pane._ipopPane.onOver, true);
      delete pane._ipopPane;
    },
    clearPending() { pending = null; },
    // Called after the reply renders: hands over what was dropped while it was closed.
    flushPending() {
      if (!pending) return false;
      const input = document.querySelector(".mqr-file-input");
      if (!input) return false;
      const { files, folders, unreadable } = pending;
      pending = null;
      return deliver(input, files, folders, unreadable);
    },
    // A screenshot pasted into the reply becomes an attachment (text pastes stay text).
    bindPaste(el) {
      if (!el || el._ipopMailPaste) return;
      el._ipopMailPaste = e => {
        const files = pastedFiles(e);
        // Office copies text with an image rendition attached: pasting text must stay text.
        if (!files.length || [...(e.clipboardData.types || [])].includes("text/plain")) return;
        const input = (el.closest(".mqr-e") || document).querySelector(".mqr-file-input");
        if (input && deliver(input, files, [])) e.preventDefault();
      };
      el.addEventListener("paste", el._ipopMailPaste);
    },
    unbindPaste(el) {
      if (!el || !el._ipopMailPaste) return;
      el.removeEventListener("paste", el._ipopMailPaste);
      delete el._ipopMailPaste;
    },
    pastedFiles,
    // New Message window: while files are dragged over it the drop zone says "Release to attach N files".
    // (The drop itself is ipop.mailBindDropZone on the same element; this only fills in the number.)
    bindDropCount(el) {
      if (typeof el === "string") el = document.querySelector(el);
      if (!el || el._ipopDropCount) return;
      const set = n => { const t = el.querySelector(".mc-dz-n"); if (t) t.textContent = n > 1 ? n + " files" : n === 1 ? "1 file" : "files"; };
      const onOver = e => { if (hasFiles(e)) set((e.dataTransfer.items || []).length); };
      const reset = () => set(0);
      el.addEventListener("dragenter", onOver, true);
      el.addEventListener("dragover", onOver, true);
      el.addEventListener("drop", reset, true);
      window.addEventListener("dragend", reset);
      el._ipopDropCount = { onOver, reset };
    },
    unbindDropCount(el) {
      if (typeof el === "string") el = document.querySelector(el);
      if (!el || !el._ipopDropCount) return;
      const h = el._ipopDropCount;
      el.removeEventListener("dragenter", h.onOver, true);
      el.removeEventListener("dragover", h.onOver, true);
      el.removeEventListener("drop", h.reset, true);
      window.removeEventListener("dragend", h.reset);
      delete el._ipopDropCount;
    },
    // A screenshot pasted into the full editor lands inline; this floating choice lets the person make it an attachment.
    pasteChoice(img, file, changed) {
      document.querySelectorAll(".mail-paste-choice").forEach(e => e.remove());
      const pill = document.createElement("div");
      pill.className = "mail-paste-choice";
      pill.setAttribute("role", "group");
      pill.setAttribute("aria-label", "Pasted image");
      pill.innerHTML = '<button type="button" class="on" data-act="inline">Inline</button><button type="button" data-act="attach">Make attachment</button>';
      document.body.appendChild(pill);
      const place = () => {
        if (!img.isConnected) { close(); return; }
        const r = img.getBoundingClientRect();
        pill.style.left = Math.max(8, Math.min(innerWidth - pill.offsetWidth - 8, r.right - pill.offsetWidth - 8)) + "px";
        pill.style.top = Math.max(8, Math.min(innerHeight - 48, r.top + 8)) + "px";
      };
      const timer = setInterval(place, 250);
      const close = () => { clearInterval(timer); document.removeEventListener("mousedown", away, true); pill.remove(); };
      const away = e => { if (!pill.contains(e.target)) close(); };
      document.addEventListener("mousedown", away, true);
      setTimeout(close, 12000);
      pill.addEventListener("click", e => {
        const act = e.target.closest("button") && e.target.closest("button").dataset.act;
        if (act === "attach") {
          const named = pastedFiles({ clipboardData: { items: [{ kind: "file", getAsFile: () => file }], types: [] } });
          const input = document.querySelector(".outlook-composer .mc-file-input");
          // The page may refuse the file and the upload may fail: the picture goes only once its file is attached.
          ipop._mailOnAttached = f => {
            if (f.name !== named[0].name || f.size !== named[0].size || !img.isConnected) return;
            img.remove();
            if (changed) changed();
          };
          if (!deliver(input, named, [])) ipop._mailOnAttached = null;
        }
        close();
      });
      place();
    },
  };
})();
