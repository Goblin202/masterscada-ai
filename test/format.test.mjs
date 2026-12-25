import test from 'node:test';
import assert from 'node:assert/strict';
import { formatResult } from '../src/format.mjs';

test('compact JSON for ordinary results', () => {
  assert.equal(formatResult({ a: 1, b: [1, 2], n: 10n }), '{"a":1,"b":[1,2],"n":"10"}');
  assert.equal(formatResult(undefined), 'null');
});

test('__text body is emitted as plain text after a JSON header', () => {
  const out = formatResult({ path: 'Объекты', truncated: false, __text: '1 Объекты :Item [2]\n  2 PV :ObjectInstance\n' });
  assert.equal(out, '{"path":"Объекты","truncated":false}\n1 Объекты :Item [2]\n  2 PV :ObjectInstance');
});

test('empty __text leaves a parseable JSON header', () => {
  assert.deepEqual(JSON.parse(formatResult({ total: 0, __text: '' })), { total: 0 });
});

test('oversized results are cut with a hint', () => {
  const out = formatResult({ rows: 'я'.repeat(5000) }, 2000);
  assert.ok(out.length < 2400);
  assert.match(out, /ОБРЕЗАНО: ответ 5011 символов, показано 2000/);
});
