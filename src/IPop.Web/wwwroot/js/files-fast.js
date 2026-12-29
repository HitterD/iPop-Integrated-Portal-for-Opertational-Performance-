// Files page speed helpers (audit item 62, F-2 and B-6). Loaded as an ES module by FileState / FileLinks.
//
//   Listing cache: the last KEEP folder listings, kept in IndexedDB per account (nik), site and path, so a folder that was
//   opened before shows at once even after a page reload or a new tab. The page renders it first and revalidates against
//   the API; `etag` (entry count + newest modified time + a checksum of names and sizes) lets it skip a re-render when
//   nothing changed. Never holds anything for a second account: a put removes every entry of other accounts.
//
//   saveUrl: hands a signed /api/files/get/… URL to the browser's own download manager, so a 300 MB file never passes
//   through the WASM heap as a byte[] and a base64 string.
export const DB_NAME = "ipop-files-cache";   // FileState.ListingDatabase (AuthState deletes it on sign-out)
const LISTINGS = "listings";
const META = "meta";
const KEEP = 60;
const MAX_ITEMS = 20000;

let factory = () => globalThis.indexedDB;
let opening = null;

/** Tests swap IndexedDB for a fake; null resets the open connection. */
export function useFactory(f) { factory = f || (() => globalThis.indexedDB); opening = null; }

function open() {
  if (opening) return opening;
  opening = new Promise(resolve => {
    try {
      const idb = factory();
      if (!idb) return resolve(null);
      const req = idb.open(DB_NAME, 1);
      req.onupgradeneeded = () => {
        const db = req.result;
        if (!db.objectStoreNames.contains(LISTINGS)) db.createObjectStore(LISTINGS, { keyPath: "key" });
        if (!db.objectStoreNames.contains(META)) db.createObjectStore(META, { keyPath: "key" });
      };
      req.onsuccess = () => {
        const db = req.result;
        // A sign-out in this or another tab deletes the database: let go of it so the delete is not left waiting.
        db.onversionchange = () => { db.close(); opening = null; };
        resolve(db);
      };
      req.onerror = () => resolve(null);
      req.onblocked = () => resolve(null);
    } catch { resolve(null); }
  });
  return opening;
}

const asPromise = req => new Promise((resolve, reject) => { req.onsuccess = () => resolve(req.result); req.onerror = () => reject(req.error); });
const done = tx => new Promise((resolve, reject) => { tx.oncomplete = () => resolve(); tx.onerror = () => reject(tx.error); tx.onabort = () => reject(tx.error); });
const keyOf = (nik, server, path) => `${nik}|${String(server).toLowerCase()}|${path}`;

/** The saved listing { items, etag, total, savedAt } or null. Any failure is a miss: the cache only ever speeds things up. */
export async function getListing(nik, server, path) {
  try {
    const db = await open();
    if (!db || !nik) return null;
    const key = keyOf(nik, server, path);
    const tx = db.transaction([LISTINGS, META], "readwrite");
    const row = await asPromise(tx.objectStore(LISTINGS).get(key));
    if (!row || row.nik !== nik) return null;
    // Opened again: the entry is the freshest one for the trim below.
    tx.objectStore(META).put({ key, nik, server: row.server, savedAt: Date.now() });
    return { items: row.items, etag: row.etag, total: row.total, savedAt: row.savedAt };
  } catch { return null; }
}

/** Saves a complete listing. Entries of other accounts and anything beyond the newest KEEP are removed in the same go. */
export async function putListing(nik, server, path, items, etag, total) {
  try {
    const db = await open();
    if (!db || !nik || !Array.isArray(items) || items.length > MAX_ITEMS) return false;
    const key = keyOf(nik, server, path);
    const now = Date.now();
    const tx = db.transaction([LISTINGS, META], "readwrite");
    const listings = tx.objectStore(LISTINGS), meta = tx.objectStore(META);
    listings.put({ key, nik, server: String(server).toLowerCase(), path, etag, total: total ?? items.length, savedAt: now, items });
    meta.put({ key, nik, server: String(server).toLowerCase(), savedAt: now });
    const all = await asPromise(meta.getAll());
    const mine = all.filter(m => m.nik === nik).sort((a, b) => b.savedAt - a.savedAt);
    for (const m of all) if (m.nik !== nik) { listings.delete(m.key); meta.delete(m.key); }
    for (const m of mine.slice(KEEP)) { listings.delete(m.key); meta.delete(m.key); }
    await done(tx);
    return true;
  } catch { return false; }
}

/** One site's listings of this account (its NAS sign-in changed, so what was cached may belong to another NAS account). */
export async function clearServer(nik, server) {
  try {
    const db = await open();
    if (!db) return;
    const tx = db.transaction([LISTINGS, META], "readwrite");
    const listings = tx.objectStore(LISTINGS), meta = tx.objectStore(META);
    const s = String(server).toLowerCase();
    for (const m of await asPromise(meta.getAll())) if (m.nik === nik && m.server === s) { listings.delete(m.key); meta.delete(m.key); }
    await done(tx);
  } catch { /* nothing cached to clear */ }
}

/** Sign-out: nothing stays for the next person on this browser. */
export async function clearAll() {
  try {
    const db = await open();
    if (!db) return;
    const tx = db.transaction([LISTINGS, META], "readwrite");
    tx.objectStore(LISTINGS).clear();
    tx.objectStore(META).clear();
    await done(tx);
  } catch { /* nothing cached to clear */ }
}

/** Saves a file that .NET already has (a DotNetStreamReference), under its own name. */
export async function saveStream(stream, name) {
  const url = URL.createObjectURL(new Blob([await stream.arrayBuffer()], { type: "application/octet-stream" }));
  saveUrl(url, name);
  setTimeout(() => URL.revokeObjectURL(url), 60000);
}

/** A direct download: the browser fetches `url` itself; the file name comes from the response's Content-Disposition. */
export function saveUrl(url, name) {
  const a = document.createElement("a");
  a.href = url;
  if (name) a.download = name;
  a.rel = "noopener";
  a.style.display = "none";
  document.body.appendChild(a);
  a.click();
  setTimeout(() => a.remove(), 1000);
}
