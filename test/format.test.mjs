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

test('a long list is cut between items: valid JSON with nextOffset', () => {
  const rows = Array.from({ length: 400 }, (_, i) => ({ id: i, path: 'Объекты.PV' + i }));
  const out = formatResult({ total: 900, offset: 100, rows }, 3000);
  assert.ok(out.length <= 3000);
  const r = JSON.parse(out);
  assert.ok(r.rows.length > 50);
  assert.equal(r.nextOffset, 100 + r.rows.length);
  assert.match(r.cut, new RegExp(`показано ${r.rows.length} из 400`));
});

test('a cut window keeps only the links of the elements shown', () => {
  const elements = Array.from({ length: 100 }, (_, i) => ({ id: i, name: 'b' + i, x: 1, y: 2 }));
  const links = elements.map(e => ({ id: 1000 + e.id, from: ['Объекты.T' + e.id], to: [`Схема.${e.name}.Параметры.Текст`] }));
  const r = JSON.parse(formatResult({ id: 1, total: 100, offset: 0, count: 100, truncated: false, elements, links }, 4000));
  assert.equal(r.links.length, r.elements.length);
  assert.equal(r.nextOffset, r.elements.length);
  assert.equal(r.truncated, true);
});

test('long text is cut at a line, a long array at an item', () => {
  const body = Array.from({ length: 500 }, (_, i) => `строка ${i}`).join('\n');
  const out = formatResult({ offset: 10, __text: body }, 2000);
  const last = out.split('\n').at(-1), n = Number(last.match(/строк (\d+) из 500/)[1]);
  assert.match(last, new RegExp(`offset=${10 + n}`));
  assert.equal(out.split('\n').at(-2), `строка ${n - 1}`);
  const arr = formatResult(Array.from({ length: 200 }, (_, i) => ({ id: i, t: 'значение' })), 2000);
  assert.ok(Array.isArray(JSON.parse(arr.split('\n')[0])));
  assert.match(arr, /из 200/);
});
