const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

// The API image starts through /bin/sh (deploy/docker/api-entrypoint.sh). dash drops every variable whose name is not a
// shell name, so "Logging__LogLevel__Microsoft.X" was set in the ConfigMap and never reached the API (B103).
const read = (file) => fs.readFileSync(path.join(__dirname, '..', file), 'utf8').replace(/\r\n/g, '\n');

test('every setting of the API ConfigMap has a name that sh passes on', () => {
  const map = read('deploy/k8s/apps/ipop-base/config.yaml').split(/^---$/m).find((d) => /^  name: ipop-api-env$/m.test(d));
  assert.ok(map, 'ConfigMap ipop-api-env not found');
  const names = [...map.split(/^data:$/m)[1].matchAll(/^  "?([^\s#":]+)"?:/gm)].map((m) => m[1]);
  assert.ok(names.length > 20, `only ${names.length} settings found`);
  assert.deepEqual(names.filter((n) => !/^[A-Za-z_][A-Za-z0-9_]*$/.test(n)), []);
});

test('the staging overlay adds no such name either', () => {
  const names = [...read('deploy/k8s/apps/ipop-staging/kustomization.yaml').matchAll(/path: \/data\/(\S+)/g)].map((m) => m[1]);
  assert.ok(names.length > 0);
  assert.deepEqual(names.filter((n) => !/^[A-Za-z_][A-Za-z0-9_]*$/.test(n)), []);
});

test('the API logs no routine SQL, and the levels live in appsettings.json', () => {
  const levels = JSON.parse(read('src/IPop.Api/appsettings.json').replace(/^\uFEFF/, '')).Logging.LogLevel;
  assert.equal(levels['Microsoft.EntityFrameworkCore.Database.Command'], 'Warning');
  assert.equal(levels['Microsoft.AspNetCore'], 'Warning');
});
