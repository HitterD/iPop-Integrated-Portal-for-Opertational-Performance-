// NIK_SHAPE (tests/nik-shape.cjs) must catch a real NIK anywhere a leak can show up, and must not fire on a random GUID that happens to contain "19-0972".
// Regression: CI run 50988342653 failed "no NIK anywhere in the directory payload: 19-0972" (19-0972 is not a seeded NIK; it was a piece of a GUID).
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const { NIK_SHAPE } = require('./nik-shape.cjs');

// Real leaks: red.
for (const leak of ['{"nik":"19-0100"}', '{"nik":"19-0999","name":"x"}', 'nik=19-0500&x=1', 'chat?p=19-0100', '/api/chat/users/19-0100', 'Ratna (19-0100)',
  '19-0100', '{"recipientNik":"19-0500"}', '"ME-1"', '"senderNik":"ADM-1"', 'NH-19-0100', 'mailto:19-0100@x', '["19-0100","19-0101"]']) {
  assert.ok(NIK_SHAPE.test(leak), `must catch the leak: ${leak}`);
}
// A GUID with the old false-positive in every position it can occur: green.
for (const guid of ['a1b2c319-0972-4abc-8def-0123456789ab',      // end of group 1 + start of group 2
  '01234567-89ab-4cde-8f19-0972abcdef01',                      // end of group 4 + start of group 5
  'deadbe19-0000-4000-8000-000000000001', '00000019-0123-4123-8123-123412341234', 'ffffff19-0999-7fff-bfff-ffffffffffff']) {
  assert.ok(!NIK_SHAPE.test(guid), `a GUID is not a NIK: ${guid}`);
  assert.ok(!NIK_SHAPE.test(JSON.stringify([{ id: guid, nik: null, name: 'Budi Santoso' }])), `a GUID inside a payload is not a NIK: ${guid}`);
  assert.ok(!NIK_SHAPE.test(`/api/chat/users/${guid}?x=1`), `a GUID in a path is not a NIK: ${guid}`);
}
// Random GUIDs: never red. 300,000 v4 GUIDs include ~36 that contain the old pattern.
let oldPattern = 0;
for (let i = 0; i < 300000; i++) {
  const id = crypto.randomUUID();
  if (/19-0\d{3}/.test(id)) oldPattern++;
  assert.ok(!NIK_SHAPE.test(id), `random GUID flagged: ${id}`);
}
console.log(`ok (${oldPattern} of 300000 random GUIDs contained the old pattern, none flagged)`);
