// Run with: node tests/files-fast.test.mjs
// F-2 (audit item 62): the listing cache lives in IndexedDB per account, trims to the newest 60, never keeps a second
// account's entries, and any failure is a plain miss. Runs the real module against a tiny in-memory IndexedDB.
import assert from "node:assert/strict";
import { pathToFileURL } from "node:url";
import path from "node:path";

class Req { constructor() { this.result = undefined; this.error = null; this.onsuccess = null; this.onerror = null; } }
const settle = (req, result) => { req.result = result; queueMicrotask(() => req.onsuccess && req.onsuccess()); return req; };

class Store {
  constructor(data) { this.data = data; }
  get(k) { return settle(new Req(), structuredClone(this.data.get(k))); }
  put(v) { this.data.set(v.key, structuredClone(v)); return settle(new Req(), v.key); }
  delete(k) { this.data.delete(k); return settle(new Req(), undefined); }
  getAll() { return settle(new Req(), [...this.data.values()].map(v => structuredClone(v))); }
  clear() { this.data.clear(); return settle(new Req(), undefined); }
}
class Db {
  constructor() { this.stores = new Map(); this.objectStoreNames = { contains: n => this.stores.has(n) }; }
  createObjectStore(n) { this.stores.set(n, new Map()); }
  close() { this.closed = (this.closed || 0) + 1; }
  transaction() {
    const tx = { oncomplete: null, objectStore: n => new Store(this.stores.get(n)) };
    setTimeout(() => tx.oncomplete && tx.oncomplete(), 5);
    return tx;
  }
}
let db;
const fakeIdb = { open() { const r = new Req(); db ??= new Db(); const fresh = db.stores.size === 0; queueMicrotask(() => { r.result = db; if (fresh) r.onupgradeneeded?.(); r.onsuccess?.(); }); return r; } };

const mod = await import(pathToFileURL(path.join(import.meta.dirname, "../src/IPop.Web/wwwroot/js/files-fast.js")).href);
mod.useFactory(() => fakeIdb);

const items = n => Array.from({ length: n }, (_, i) => ({ name: `f${i}`, path: `/s/f${i}`, isDir: false, size: i, mtime: 1000 + i }));

// A saved listing comes back as saved, per account / site / path.
assert.equal(await mod.getListing("A", "spj", "/s/docs"), null, "nothing cached yet");
assert.equal(await mod.putListing("A", "spj", "/s/docs", items(5000), "5000-5999", 5000), true);
const hit = await mod.getListing("A", "SPJ", "/s/docs");
assert.equal(hit.items.length, 5000);
assert.equal(hit.etag, "5000-5999");
assert.equal(await mod.getListing("A", "krw", "/s/docs"), null, "another site is another entry");
assert.equal(await mod.getListing("B", "spj", "/s/docs"), null, "another account never reads it");

// Only the newest 60 stay.
for (let i = 0; i < 70; i++) await mod.putListing("A", "spj", `/s/f${i}`, items(3), `e${i}`, 3);
assert.equal((await mod.getListing("A", "spj", "/s/f69")).etag, "e69");
assert.equal(await mod.getListing("A", "spj", "/s/f0"), null, "the oldest was trimmed");
assert.equal(db.stores.get("listings").size, 60);

// A second account's save removes the first account's entries (shared browser).
await mod.putListing("B", "spj", "/s/mine", items(2), "x", 2);
assert.equal(await mod.getListing("A", "spj", "/s/f69"), null);
assert.equal(db.stores.get("listings").size, 1);

// One site's entries go when its NAS sign-in changes.
await mod.putListing("B", "krw", "/k/a", items(1), "k", 1);
await mod.clearServer("B", "spj");
assert.equal(await mod.getListing("B", "spj", "/s/mine"), null);
assert.notEqual(await mod.getListing("B", "krw", "/k/a"), null);

// A delete of the database (sign-out in another tab) finds the connection closed, and the next call reopens cleanly.
const conn = await new Promise(r => { const q = fakeIdb.open(); q.onsuccess = () => r(q.result); });
conn.onversionchange?.();
assert.equal(db.closed, 1, "the connection was released for the delete");
await mod.putListing("B", "krw", "/k/again", items(1), "k2", 1);
assert.notEqual(await mod.getListing("B", "krw", "/k/again"), null);

// Sign-out clears everything.
await mod.clearAll();
assert.equal(db.stores.get("listings").size, 0);

// Without IndexedDB (private mode, blocked) every call is a harmless miss.
mod.useFactory(() => undefined);
assert.equal(await mod.getListing("A", "spj", "/x"), null);
assert.equal(await mod.putListing("A", "spj", "/x", items(1), "e", 1), false);
mod.useFactory(() => ({ open() { const r = new Req(); queueMicrotask(() => r.onerror?.()); return r; } }));
assert.equal(await mod.getListing("A", "spj", "/x"), null);
console.log("files-fast: ok");
