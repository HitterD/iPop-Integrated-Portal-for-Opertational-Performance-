// Notes people pickers and org-chart lookups: keyed by user id, twin names told apart by site/email, never a NIK or position.
import test from 'node:test';
import assert from 'node:assert/strict';
import { withPersonHints } from '../src/people-label.js';
import { createDrawPeople } from '../src/draw-people.js';

const json = body => ({ ok: true, json: async () => body });

test('hint: Department · Site, email only for twin names', () => {
  const out = withPersonHints([
    { id: 'u1', name: 'Budi Santoso', department: 'ICT', site: 'Sepanjang', email: 'budi.s@santos.co.id' },
    { id: 'u2', name: 'budi santoso', department: 'ICT', site: 'Karawang', email: 'budi.k@santos.co.id' },
    { id: 'u3', name: 'Rina', department: 'Finance', site: null, email: 'rina@santos.co.id' },
  ]);
  assert.equal(out[0].hint, 'ICT · Sepanjang · budi.s@santos.co.id');
  assert.equal(out[1].hint, 'ICT · Karawang · budi.k@santos.co.id');
  assert.equal(out[2].hint, 'Finance');
});

test('hint: never builds from nik or position', () => {
  const [p] = withPersonHints([{ id: 'u1', name: 'A', department: 'ICT', nik: '123456', position: 'Manager' }]);
  assert.equal(p.hint, 'ICT');
});

test('org chart search: keyed by user id, rows without one are dropped, no NIK or position in the result', async () => {
  const dp = createDrawPeople(async () => json([
    { nik: '9001', userId: 'g1', name: 'Rina S', position: 'Manager', department: 'ICT', site: 'Sepanjang', email: 'r@x.id' },
    { nik: '9002', name: 'Old Row', department: 'ICT' },
  ]), '', async () => ({}));
  const res = await dp.search('rin');
  assert.deepEqual(res, [{ key: 'g1', name: 'Rina S', dept: 'ICT', hint: 'ICT · Sepanjang' }]);
  assert.ok(!JSON.stringify(res).match(/9001|Manager|nik|position/i));
});

test('org chart team: relations asked by id, rows and photos keyed by id', async () => {
  const asked = [];
  const api = async path => {
    asked.push(path);
    return json({ manager: { nik: '1', userId: 'm1', name: 'Boss', department: 'ICT' }, reports: [{ nik: '2', userId: 'r1', name: 'Rep', department: 'ICT' }, { nik: '3', name: 'Legacy' }] });
  };
  const dp = createDrawPeople(api, 'https://api', async () => ({ m1: 'photoM', r1: 'photoR' }));
  const rows = await dp.team({ key: 'me1', name: 'Me', dept: 'ICT' });
  assert.deepEqual(asked, ['/api/directory/employees/me1/relations']);
  assert.deepEqual(rows.map(r => [r.key, r.managerKey, r.photo]), [['m1', null, 'photoM'], ['me1', 'm1', null], ['r1', 'me1', 'photoR']]);
  assert.ok(!JSON.stringify(rows).match(/"(nik|position)"/i));
  assert.equal(dp.photo('abc'), 'https://api/api/photos/abc');
});
