import test from 'node:test';
import assert from 'node:assert/strict';
import os from 'node:os';
import path from 'node:path';
import { mkdtemp, writeFile, rm } from 'node:fs/promises';
import { z } from 'zod';
import { prepareEdit, shiftRefs } from '../src/edit.mjs';

const op = z.discriminatedUnion('op', [
  z.object({ op: z.literal('set'), id: z.number(), props: z.record(z.string(), z.any()) }),
  z.object({ op: z.literal('st'), id: z.number(), text: z.string().optional(), file: z.string().optional() }),
]);
const dir = await mkdtemp(path.join(os.tmpdir(), 'ms4-edit-'));
test.after(() => rm(dir, { recursive: true, force: true }));

test('opsFile is appended after inline ops (array or {ops}), BOM tolerated', async () => {
  const f = path.join(dir, 'ops.json');
  await writeFile(f, '﻿' + JSON.stringify({ ops: [{ op: 'set', id: 2, props: { X: 1 } }] }));
  const r = await prepareEdit({ description: 'd', ops: [{ op: 'set', id: 1, props: {} }], opsFile: f, dryRun: true }, op);
  assert.deepEqual(r.ops.map(o => o.id), [1, 2]);
  assert.equal(r.dryRun, true);
  assert.equal('opsFile' in r, false);
});

test('invalid opsFile entries are reported with their index', async () => {
  const f = path.join(dir, 'bad.json');
  await writeFile(f, JSON.stringify([{ op: 'set', id: 1, props: {} }, { op: 'nope' }]));
  await assert.rejects(prepareEdit({ opsFile: f }, op), /opsFile .*#1/);
  await assert.rejects(prepareEdit({ opsFile: path.join(dir, 'missing.json') }, op), /opsFile/);
  await assert.rejects(prepareEdit({}, op), /ops или opsFile/);
});

test('st file contents are inlined as text', async () => {
  const f = path.join(dir, 'prog.st');
  await writeFile(f, '﻿A := 1;\nB := 2;');
  const input = { ops: [{ op: 'st', id: 5, file: f }] };
  const r = await prepareEdit(input, op);
  assert.deepEqual(r.ops[0], { op: 'st', id: 5, text: 'A := 1;\nB := 2;' });
  assert.equal(input.ops[0].file, f, 'input must not be mutated');
  await assert.rejects(prepareEdit({ ops: [{ op: 'st', id: 5 }] }, op), /text или file/);
});

test('"$n" in opsFile counts from the file start; ST text is never shifted', async () => {
  const f = path.join(dir, 'refs.json');
  await writeFile(f, JSON.stringify([{ op: 'set', id: '$0.ВУ.Пуск', props: {} }, { op: 'st', id: 1, text: '$0' }]));
  const r = await prepareEdit({ ops: [{ op: 'set', id: 1, props: {} }, { op: 'set', id: 2, props: {} }], opsFile: f }, op.or(z.object({ op: z.literal('set'), id: z.string(), props: z.any() })));
  assert.equal(r.ops[2].id, '$2.ВУ.Пуск');
  assert.equal(r.ops[3].text, '$0');
});

import { runEdit } from '../src/edit.mjs';
const setOps = n => Array.from({ length: n }, (_, i) => ({ op: 'set', id: i < 1 ? 1 : '$0', props: {} }));

test('small batch: one call, created trimmed to 50, quiet drops it, createdFile gets all', async () => {
  const created = Object.fromEntries(Array.from({ length: 120 }, (_, i) => ['e' + i, i + 1]));
  const call = async () => ({ applied: 3, ops: { place: 3 }, created: { ...created }, saved: false });
  let r = await runEdit(call, null, { ops: setOps(3) });
  assert.equal(r.createdCount, 120);
  assert.equal(Object.keys(r.created).length, 50);
  r = await runEdit(call, null, { ops: setOps(3), quiet: true });
  assert.equal(r.created, undefined);
  const f = path.join(dir, 'created.json');
  r = await runEdit(call, null, { ops: setOps(3), createdFile: f });
  assert.equal(r.created, undefined);
  assert.equal(Object.keys(JSON.parse(await (await import('node:fs/promises')).readFile(f, 'utf8'))).length, 120);
});

test('big batch is split, refs carried over, result merged; failure reports applied parts', async () => {
  const calls = [];
  const call = async a => {
    calls.push({ n: a.ops.length, base: a.refsBase.length });
    if (calls.length === 3 && a.fail) throw Error('Операция #2001 (set): нет.');
    return { applied: a.ops.length, ops: { set: a.ops.length }, refs: a.ops.map((_, i) => a.refsBase.length + i + 100), created: { ['x' + calls.length]: calls.length } };
  };
  const session = async () => ({ addinVersion: '3.1.0.0' });
  const r = await runEdit(call, session, { ops: setOps(2500) });
  assert.deepEqual(calls, [{ n: 1000, base: 0 }, { n: 1000, base: 1000 }, { n: 500, base: 2000 }]);
  assert.equal(r.applied, 2500);
  assert.equal(r.ops.set, 2500);
  assert.equal(r.createdCount, 3);
  calls.length = 0;
  await assert.rejects(runEdit(call, session, { ops: setOps(2500), fail: true }), /частей: 2 из 3.*steps=2/);
  await assert.rejects(runEdit(call, async () => ({ addinVersion: '3.0.0.0' }), { ops: setOps(2500) }), /3\.1/);
});

test('"$n" pointing into an earlier part passes through; parts never exceed chunk', async () => {
  const seen = [];
  const call = async a => { seen.push(a); return { applied: a.ops.length, ops: { set: a.ops.length }, refs: a.ops.map((_, i) => a.refsBase.length + i + 1) }; };
  const ops = setOps(130); ops[120] = { op: 'set', id: '$5.ВУ.Пуск', props: {} };
  const r = await runEdit(call, async () => ({ addinVersion: '3.2.0.0' }), { ops, chunk: 50 });
  assert.deepEqual(seen.map(a => a.ops.length), [50, 50, 30]);
  assert.equal(seen[2].ops[20].id, '$5.ВУ.Пуск');
  assert.equal(seen[2].refsBase.length, 100);
  assert.equal(r.applied, 130);
});

test('created keys repeated across parts are kept, bind converters and details are summed', async () => {
  const call = async a => ({ applied: a.ops.length, ops: { place: a.ops.length }, refs: a.ops.map((_, i) => a.refsBase.length + i + 1),
    created: { '62261/nav_1': a.refsBase.length + 1 }, bindConverters: 2, details: [{ k: 0, op: 'image', r: {} }], detailsTotal: 12 });
  const r = await runEdit(call, async () => ({ addinVersion: '3.3.0.0' }), { ops: setOps(150), chunk: 50, quiet: false });
  assert.equal(r.createdCount, 3);
  assert.deepEqual(Object.keys(r.created), ['62261/nav_1', '62261/nav_1 #51', '62261/nav_1 #101']);
  assert.equal(r.bindConverters, 6);
  assert.equal(r.detailsTotal, 36);
  assert.equal(r.details.length, 3);
});

test('several opsFile: "$n" counts inside each file', async () => {
  const f1 = path.join(dir, 'floor1.json'), f2 = path.join(dir, 'floor2.json');
  await writeFile(f1, JSON.stringify([{ op: 'set', id: 1, props: {} }, { op: 'set', id: '$0', props: {} }]));
  await writeFile(f2, JSON.stringify([{ op: 'set', id: 2, props: {} }, { op: 'set', id: '$0', props: {} }]));
  const schema = op.or(z.object({ op: z.literal('set'), id: z.string(), props: z.any() }));
  const r = await prepareEdit({ ops: [{ op: 'set', id: 9, props: {} }], opsFile: [f1, f2] }, schema);
  assert.deepEqual(r.ops.map(o => o.id), [9, 1, '$1', 2, '$3']);
});

test('createdMode merge keeps keys from earlier batches; quiet drops details', async () => {
  const f = path.join(dir, 'merged.json');
  await writeFile(f, JSON.stringify({ '1/a': 1, '1/b': 2 }));
  const call = async () => ({ applied: 1, ops: { place: 1 }, created: { '1/b': 5, '2/a': 6 }, details: [{ k: 0, op: 'image', r: {} }] });
  const r = await runEdit(call, null, { ops: setOps(1), createdFile: f, createdMode: 'merge', quiet: true });
  assert.deepEqual(JSON.parse(await (await import('node:fs/promises')).readFile(f, 'utf8')), { '1/a': 1, '1/b': 5, '2/a': 6 });
  assert.equal(r.createdFileTotal, 3);
  assert.equal(r.details, undefined);
});

test('every form of "$n" is shifted: path, element name, parameter, pens, layer anchors', () => {
  const r = shiftRefs({ op: 'x', id: '$0/btn', parent: '$1.Ресурсы.Окна', target: '$2#Сообщение', above: '$3', pens: [{ to: '$4.T' }],
    remap: { '$5': '$6' }, text: '$0', props: { Текст: '$1' } }, 10);
  assert.deepEqual(r, { op: 'x', id: '$10/btn', parent: '$11.Ресурсы.Окна', target: '$12#Сообщение', above: '$13', pens: [{ to: '$14.T' }],
    remap: { '$15': '$16' }, text: '$0', props: { Текст: '$1' } });
  assert.equal(shiftRefs({ id: '$1x' }, 5).id, '$1x', 'не ссылка');
});

test('notes ("_comment") in opsFile are ignored', async () => {
  const f = path.join(dir, 'notes.json');
  const strict = z.discriminatedUnion('op', [z.strictObject({ op: z.literal('set'), id: z.number() })]);
  await writeFile(f, JSON.stringify([{ op: 'set', id: 1, _comment: 'кнопка' }]));
  assert.deepEqual((await prepareEdit({ opsFile: f }, strict)).ops, [{ op: 'set', id: 1 }]);
  await writeFile(f, JSON.stringify([{ op: 'set', id: 1, comment: 'кнопка' }]));
  await assert.rejects(prepareEdit({ opsFile: f }, strict), /comment/);
});

test('warnings and counters of all parts reach the answer, numbered through the whole batch', async () => {
  const ops = Array.from({ length: 5 }, (_, i) => ({ op: 'set', id: i + 1 }));
  const bridge = async a => ({ applied: a.ops.length, ops: { set: a.ops.length }, refs: a.ops.map(o => o.id), updated: 1, warnings: [`#${(a.refsBase?.length ?? 0) + 1}: осталось в ST`] });
  const r = await runEdit(bridge, async () => ({ addinVersion: '9.0' }), { ops, chunk: 2 });
  assert.equal(r.updated, 3);
  assert.deepEqual(r.warnings, ['#1: осталось в ST', '#3: осталось в ST', '#5: осталось в ST']);
});

test('the advice to undo counts only the parts that changed something', async () => {
  const ops = Array.from({ length: 6 }, (_, i) => ({ op: 'set', id: i + 1 }));
  const bridge = undo => { let n = 0; return async a => { if (n === 2) throw Error('Операция #4 (set): сбой.'); return { applied: 2, ops: {}, refs: a.ops.map(o => o.id), undo: undo[n++] }; }; };
  const session = async () => ({ addinVersion: '9.0' });
  await assert.rejects(runEdit(bridge([true, false]), session, { ops, chunk: 2 }), /Применено частей: 2 из 3.*editor_undo steps=1\./);
  await assert.rejects(runEdit(bridge([false, false]), session, { ops, chunk: 2 }), /отменять нечего/);
  const r = await runEdit(async a => ({ applied: 2, ops: {}, refs: a.ops.map(o => o.id), undo: a.ops[0].id !== 3 }), session, { ops, chunk: 2 });
  assert.equal(r.undoSteps, 2);
});

test('an element created and then updated by upsert in one batch is counted as created', async () => {
  const r = await runEdit(async () => ({ applied: 2, ops: { place: 2 }, created: { '1/a': 5 }, updated: 1, createdNew: 1 }), null, { ops: setOps(2) });
  assert.equal(r.createdCount, 1);
  assert.equal(r.createdNew, undefined);
});
