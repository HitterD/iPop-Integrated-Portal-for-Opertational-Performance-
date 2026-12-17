// Who is "me" (or who is the organiser) in what the iPop API returns. Office rule: NIK is admin-only, so the server is moving every
// module to user ids and may stop sending other people's NIK, and later even mine. Rule: when both sides carry a user id, the ids
// decide; otherwise the NIK decides, and an empty NIK never matches anything (two hidden NIKs are not the same person).
// me = { nik, userId } as the app sends it with every window; a plain string is a NIK (older callers and tests).
(function () {
  const lc = v => String(v || '').trim().toLowerCase();
  function same(idA, nikA, idB, nikB) {
    if (lc(idA) && lc(idB)) return lc(idA) === lc(idB);
    return !!lc(nikB) && lc(nikA) === lc(nikB);
  }
  function isMe(userId, nik, me) {
    const m = typeof me === 'string' ? { nik: me } : (me || {});
    return same(userId, nik, m.userId, m.nik);
  }
  window.who = { isMe, same };
})();
