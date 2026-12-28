// Directory lookups for whiteboard org charts. Office rule: names, department and photo only, never the NIK or a position.
// People are keyed by user id (Directory step A): search rows and relations carry `userId`, photos come from `/api/photos?by=id`.
import { withPersonHints } from './people-label.js';

/// api: (path) => fetch Response; photoMap: () => Promise<{ [userId]: photoId }>.
export function createDrawPeople(api, apiBase, photoMap) {
  return {
    async search(q) {
      const r = await api(`/api/directory/member-search?q=${encodeURIComponent(q)}`);
      if (!r.ok) return [];
      const rows = (await r.json()).filter(p => p.userId);
      return withPersonHints(rows.map(p => ({ key: p.userId, name: p.name, dept: p.department || '', department: p.department, site: p.site, email: p.email })))
        .map(({ key, name, dept, hint }) => ({ key, name, dept, hint }));
    },
    /// the person, their manager and everyone who reports to them (one level), as tree rows
    async team(person) {
      const key = person?.key; if (!key) return [];
      const [rel, photos] = await Promise.all([api(`/api/directory/employees/${encodeURIComponent(key)}/relations`).then(r => (r.ok ? r.json() : null)).catch(() => null), photoMap()]);
      if (!rel) return [];
      const rows = [];
      const row = (id, name, dept, managerKey) => rows.push({ key: id, name, dept: dept || '', managerKey, photo: photos?.[id] || null });
      if (rel.manager?.userId) row(rel.manager.userId, rel.manager.name, rel.manager.department, null);
      row(key, person.name, person.dept, rel.manager?.userId || null);
      for (const p of (rel.reports || []).filter(x => x.userId)) row(p.userId, p.name, p.department, key);
      return rows;
    },
    photo: id => (id ? `${apiBase}/api/photos/${id}` : null),
  };
}
