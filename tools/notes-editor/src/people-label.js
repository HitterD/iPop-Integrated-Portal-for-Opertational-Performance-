// The second line of a person in a picker (@mention, Assign, org chart): "Department · Site", plus the email only
// when another row in the same list has the same name. Never the NIK or the position (office rule).

/// Adds `hint` to every row of one result list. Rows carry { name, department, site, email } (camelCase from the API).
export function withPersonHints(rows) {
  const list = Array.isArray(rows) ? rows : [];
  const seen = new Map();
  for (const p of list) { const k = String(p?.name || '').trim().toLowerCase(); seen.set(k, (seen.get(k) || 0) + 1); }
  return list.map(p => {
    const twin = (seen.get(String(p?.name || '').trim().toLowerCase()) || 0) > 1;
    const hint = [p?.department, p?.site, twin ? p?.email : null].filter(x => x && String(x).trim()).join(' · ');
    return { ...p, hint };
  });
}
