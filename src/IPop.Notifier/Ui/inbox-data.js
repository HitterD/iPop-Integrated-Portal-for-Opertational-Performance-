/* global module -- CommonJS export for the node tests, guarded by typeof */
// Inbox data (Notifier stage 3, notification contract §3, 4, 7, 15). With a server that answers GET preferences/focus,
// Needs action and Done cover every notification (not only the loaded pages), the tag filter runs on the server and
// Done / Undo act on whole groups. An older server (404) gets one list of everything, as before. No DOM:
// tests/notifier-inbox-data.test.cjs.
(function (root) {
  const PAGE = 100, NEEDS_PAGES = 3, MAX_KEYS = 200;
  const TAGS = ['urgent', 'sign', 'kpi', 'info'];
  const V1 = 'api/notifications/v1';
  const newestFirst = (a, b) => Date.parse(b.at) - Date.parse(a.at);
  const fresh = () => ({ rows: [], page: 1, total: 0, loaded: false, failed: false });

  // What a group action names: the server's key of each row, "r:{id}" for a row that stands alone.
  const keysOf = items => [...new Set(items.map(x => x.targetKey || 'r:' + x.id))].slice(0, MAX_KEYS);

  // api(method, path, body) → { ok, status, json } (bridge.js).
  function create(api) {
    let supported = null, tags = [], importantOnly = false, generation = 0, saving = 0, needs = [], needsIds = new Set();
    const lists = { live: fresh(), tagged: fresh(), done: fresh() };
    const nameOf = view => view === 'done' ? 'done' : tags.length ? 'tagged' : 'live';
    const queryOf = name => (name === 'done' ? '&status=done' : '') + (name !== 'live' && tags.length ? '&tag=' + tags.join(',') : '');
    const resetFiltered = () => { generation++; lists.tagged = fresh(); lists.done = fresh(); };

    async function focus() {
      const r = await api('GET', `${V1}/preferences/focus`);
      if (r.status === 404) { supported = false; importantOnly = false; if (tags.length) { tags = []; resetFiltered(); } return; }
      if (!r.ok || !r.json) return; // not known this time: what we knew stays
      supported = true;
      importantOnly = !!r.json.importantOnly;
      if (saving) return; // the person just picked: the server may not have it yet
      const next = TAGS.filter(t => (r.json.tagFilter || []).includes(t));
      if (next.join() !== tags.join()) { tags = next; resetFiltered(); }
    }

    // One list: page 1 again on every refresh (older pages already loaded stay), or the next page.
    async function page(name, more) {
      const l = lists[name], p = more ? l.page + 1 : 1, gen = generation;
      const r = await api('GET', `${V1}/inbox?page=${p}&pageSize=${PAGE}&summary=false${queryOf(name)}`);
      if (gen !== generation && name !== 'live') return true; // the filter changed meanwhile: the next load asks again
      if (!r.ok || !r.json) { l.failed = true; return false; }
      const got = r.json.items || [];
      if (more) { const ids = new Set(l.rows.map(x => x.id)); l.rows = l.rows.concat(got.filter(x => !ids.has(x.id))); l.page = p; }
      else {
        const ids = new Set(got.map(x => x.id)), oldest = got.length ? got[got.length - 1].at : null;
        l.rows = got.concat(l.rows.filter(x => l.page > 1 && oldest && !ids.has(x.id) && x.at < oldest));
        if (l.page > 1 && got.length < PAGE) l.page = 1;
      }
      l.total = r.json.totalCount || 0; l.loaded = true; l.failed = false;
      return true;
    }

    // Every open Needs action row, however old: it stays until it is done, not until it scrolls out of the first page.
    async function loadNeeds() {
      let all = [];
      for (let p = 1; p <= NEEDS_PAGES; p++) {
        const r = await api('GET', `${V1}/inbox?page=${p}&pageSize=${PAGE}&summary=false&status=needs`);
        if (!r.ok || !r.json) return false;
        const got = r.json.items || [];
        all = all.concat(got);
        if (got.length < PAGE) break;
      }
      needs = all; needsIds = new Set(all.map(x => x.id));
      return true;
    }

    // view = 'done' or anything else; more = the next page of the list on screen. False = something could not be read.
    async function load(view, more) {
      await focus();
      const name = nameOf(view);
      let ok = await page('live', more && name === 'live');
      if (supported) {
        if (!await loadNeeds()) { lists.live.failed = true; ok = false; }
        if (name !== 'live') ok = await page(name, more) && ok;
      }
      return ok;
    }

    const flag = xs => supported ? xs.map(x => Object.assign(x, { openNeeds: needsIds.has(x.id) })) : xs;
    // Everything that is in the Inbox (what the counters count): the loaded pages plus the older Needs action rows.
    function rows() {
      if (!needs.length) return flag(lists.live.rows);
      const ids = new Set(lists.live.rows.map(x => x.id));
      return flag(lists.live.rows.concat(needs.filter(x => !ids.has(x.id))).sort(newestFirst));
    }
    // What the list on screen is made of.
    function shown(view) {
      const name = supported ? nameOf(view) : 'live';
      if (name === 'live') return rows();
      return name === 'done' ? lists.done.rows.map(x => Object.assign(x, { openNeeds: false })) : flag(lists.tagged.rows);
    }
    const current = view => lists[supported ? nameOf(view) : 'live'];

    // Optimistic change: the rows leave every list at once; the returned function puts them back.
    function remove(ids) {
      const set = new Set(ids), before = [], keptNeeds = needs;
      for (const l of Object.values(lists)) {
        const gone = l.rows.filter(x => set.has(x.id));
        if (!gone.length) continue;
        before.push([l, gone]);
        l.rows = l.rows.filter(x => !set.has(x.id)); l.total = Math.max(0, l.total - gone.length);
      }
      const goneNeeds = keptNeeds.filter(x => set.has(x.id));
      needs = needs.filter(x => !set.has(x.id));
      return () => {
        for (const [l, gone] of before) {
          const have = new Set(l.rows.map(x => x.id)), back = gone.filter(x => !have.has(x.id));
          l.rows = l.rows.concat(back).sort(newestFirst); l.total += back.length;
        }
        const have = new Set(needs.map(x => x.id));
        needs = needs.concat(goneNeeds.filter(x => !have.has(x.id)));
      };
    }
    function setRead(ids, read) {
      const set = new Set(ids);
      for (const xs of [lists.live.rows, lists.tagged.rows, lists.done.rows, needs]) xs.forEach(x => { if (set.has(x.id)) x.isRead = read; });
    }

    // done | undone on a whole group. upTo = the newest one the person saw: later news stays as it is.
    async function act(action, items, upTo) {
      const r = await api('POST', `${V1}/groups/actions`, { action, keys: keysOf(items), upTo });
      return !!r.ok;
    }

    // The tags picked belong to the account, so the web shows the same ones.
    async function setTags(next) {
      const before = tags;
      tags = TAGS.filter(t => next.includes(t));
      resetFiltered();
      saving++;
      const r = await api('PUT', `${V1}/preferences/focus`, { tagFilter: tags });
      saving--;
      if (!r.ok) { tags = before; resetFiltered(); } // not saved: the chips go back to what the account has
      return !!r.ok;
    }

    return {
      load, rows, shown, remove, setRead, act, setTags,
      supported: () => supported === true, tags: () => tags.slice(), importantOnly: () => importantOnly,
      loaded: view => current(view).loaded, failed: view => current(view).failed || (supported === true && lists.live.failed && nameOf(view) === 'live'),
      total: view => current(view).total, count: view => current(view).rows.length,
      older: view => Math.max(0, current(view).total - current(view).rows.length),
    };
  }

  const api = { create, keysOf, TAGS, PAGE };
  if (typeof module !== 'undefined' && module.exports) module.exports = api;
  else root.inboxData = api;
})(typeof window !== 'undefined' ? window : globalThis);
