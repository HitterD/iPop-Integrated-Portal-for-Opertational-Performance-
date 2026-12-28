// findNik (tests/nik-shape.cjs) must catch a real NIK anywhere a leak can show up, and must not fire on a random GUID that happens to contain "19-0972".
// Regression: CI run 50988342653 failed "no NIK anywhere in the directory payload: 19-0972" (19-0972 is not a seeded NIK; it was a piece of a GUID).
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const { findNik } = require('./nik-shape.cjs');

const G1 = 'a1b2c319-0972-4abc-8def-0123456789ab';     // 19-0972 across groups 1-2
const G2 = '01234567-89ab-4cde-8f19-0972abcdef01';     // 19-0972 across groups 4-5

// Real leaks: red. Includes every realistic raw form (REST body, raw realtime frame, link, page text) and the shapes the first fix (a lookbehind) missed.
const LEAKS = ['{"nik":"19-0100"}', '{"nik":"19-0999","name":"x"}', 'nik=19-0500&x=1', 'chat?p=19-0100', '/api/chat/users/19-0100', 'Ratna (19-0100)',
  '19-0100', '{"recipientNik":"19-0500"}', '"ME-1"', '"senderNik":"ADM-1"', 'NH-19-0100', 'mailto:19-0100@x', '["19-0100","19-0101"]',
  '19-0501', '19-0600', '19-0700',
  // JSON escapes in a raw body / frame
  '"x\\u002719-0100"', '"x\\u003E19-0100"', '"x\\n19-0100"',
  // URL-encoded
  '%2219-0100', '%3D19-0100', '%2F19-0100',
  // glued to letters (the app uses people=p<id>)
  'u19-0100', 'p19-0100.jpg', 'NIK19-0100', 'people=p19-0100',
  // next to a GUID: the GUID is blanked, the NIK beside it is not
  `${G1},19-0100`, `19-0100,${G1}`, `${G1}19-0100`, `19-0100${G1}`, `/api/chat/users/${G2}/19-0500`, `{"id":"${G1}","nik":"19-0100"}`];
for (const leak of LEAKS) assert.notEqual(findNik(leak), undefined, `must catch the leak: ${leak}`);

// A GUID with the old false-positive in every position it can occur: green.
for (const guid of [G1, G2, 'deadbe19-0000-4000-8000-000000000001', '00000019-0123-4123-8123-123412341234', 'ffffff19-0999-7fff-bfff-ffffffffffff', G1.toUpperCase()]) {
  assert.equal(findNik(guid), undefined, `a GUID is not a NIK: ${guid}`);
  assert.equal(findNik(JSON.stringify([{ id: guid, nik: null, name: 'Budi Santoso' }])), undefined, `a GUID inside a payload is not a NIK: ${guid}`);
  assert.equal(findNik(`/api/chat/users/${guid}?x=1`), undefined, `a GUID in a path is not a NIK: ${guid}`);
  assert.equal(findNik(`people=p${guid}`), undefined, `a prefixed GUID is not a NIK: ${guid}`);
}
// The first fix (lookbehind only) let the escaped / encoded / glued leaks through; this pins that the old lookbehind pattern really did miss them.
const lookbehindOnly = /(?<![0-9A-Za-z])(?:19-0\d{3}|ME-1|ADM-1)/;
assert.ok(['"x\\u002719-0100"', '%2219-0100', 'p19-0100.jpg', 'NIK19-0100'].every(l => !lookbehindOnly.test(l) && findNik(l)), 'lookbehind-only misses what findNik catches');

// Random GUIDs: never red. 300,000 v4 GUIDs include ~36 that contain the old pattern.
let oldPattern = 0;
for (let i = 0; i < 300000; i++) {
  const id = crypto.randomUUID();
  if (/19-0\d{3}/.test(id)) oldPattern++;
  assert.equal(findNik(id), undefined, `random GUID flagged: ${id}`);
}
console.log(`ok (${oldPattern} of 300000 random GUIDs contained the old pattern, none flagged)`);
