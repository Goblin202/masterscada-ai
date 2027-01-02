// editor_edit on the server side: ops from opsFile are appended (big generated batches are passed by path instead of
// being retyped by the model), st ops get their file contents inlined, batches above `chunk` ops are split into
// consecutive transactions with "$n" kept global, and the list of created items goes to a file instead of the context.
import { readFile, writeFile, mkdir } from 'node:fs/promises';
import path from 'node:path';
import { z } from 'zod';
import { versionAtLeast } from './editor.mjs';

export const MAX_OPS = 20000;
export const CHUNK = 1000;
// Created items listed in the response; the rest only as a count (full list: createdFile).
export const CREATED_INLINE = 50;

// Keys whose values are item references; "$n" in them is shifted when opsFile follows inline ops.
// Every form counts: "$3", "$3.Путь", "$3/элемент", "$3#Параметр".
const REF_KEYS = ['id', 'ids', 'parent', 'source', 'to', 'from', 'root', 'target', 'library', 'above', 'below'];
const REF = /^\$(\d+)(?=$|[./#])/;

export function shiftRefs(o, by) {
  if (!by) return o;
  const shift = v => typeof v === 'string' ? v.replace(REF, (_, n) => `$${Number(n) + by}`) : v;
  const r = { ...o };
  for (const k of REF_KEYS) if (k in r) r[k] = Array.isArray(r[k]) ? r[k].map(shift) : shift(r[k]);
  if (r.remap && typeof r.remap === 'object') r.remap = Object.fromEntries(Object.entries(r.remap).map(([k, v]) => [shift(k), shift(v)]));
  if (Array.isArray(r.pens)) r.pens = r.pens.map(p => ({ ...p, to: shift(p.to) }));
  return r;
}

// Generators leave notes in their files ("_comment"): keys starting with "_" are not part of the operation.
const withoutNotes = o => o && typeof o === 'object' && !Array.isArray(o)
  ? Object.fromEntries(Object.entries(o).filter(([k]) => !k.startsWith('_'))) : o;

export async function prepareEdit({ opsFile, ...args }, opSchema) {
  let ops = args.ops ?? [];
  // Several files (one per window/floor): "$n" in each counts from that file's first op.
  for (const file of opsFile == null ? [] : [].concat(opsFile)) {
    const opsFile = file;
    let data;
    try { data = JSON.parse((await readFile(opsFile, 'utf8')).replace(/^﻿/, '')); }
    catch (e) { throw Error(`opsFile: ${e.message}`); }
    const list = Array.isArray(data) ? data : data?.ops;
    const parsed = z.array(opSchema).min(1).max(MAX_OPS).safeParse(Array.isArray(list) ? list.map(withoutNotes) : list);
    if (!parsed.success)
      throw Error(`opsFile ${path.basename(opsFile)}: ` + parsed.error.issues.slice(0, 5).map(i => `#${i.path.join('.')}: ${i.message}`).join('; '));
    // "$n" inside the file counts from the file's first op, whatever is passed inline before it.
    ops = [...ops, ...parsed.data.map(o => shiftRefs(o, ops.length))];
  }
  if (!ops.length) throw Error('Задайте ops или opsFile.');
  if (ops.length > MAX_OPS) throw Error(`Не более ${MAX_OPS} операций за вызов.`);
  ops = ops.map(o => ({ ...o }));
  for (const o of ops) {
    if (o.op !== 'st') continue;
    if (o.file) {
      try { o.text = await readFile(o.file, 'utf8'); } catch (e) { throw Error(`st file: ${e.message}`); }
      delete o.file;
    }
    if (typeof o.text !== 'string') throw Error('Для st нужен text или file.');
    o.text = o.text.replace(/^﻿/, '');
  }
  return { ...args, ops };
}

// createdFile: replace (default) or merge into the {key: id} already in the file (keys of a later batch win).
async function writeCreated(file, created, mode) {
  let all = created;
  if (mode === 'merge') {
    try { all = { ...JSON.parse((await readFile(file, 'utf8')).replace(/^\uFEFF/, '')), ...created }; }
    catch (e) { if (e.code !== 'ENOENT') throw Error(`createdFile: ${e.message}`); }
  }
  await mkdir(path.dirname(path.resolve(file)), { recursive: true });
  await writeFile(file, JSON.stringify(all, null, 1), 'utf8');
  return Object.keys(all).length;
}

// call(args, {timeoutMs}) → bridge "edit" result; session() → the editor session (for its add-in version).
export async function runEdit(call, session, { quiet, createdFile, createdMode, chunk = CHUNK, ...args }) {
  const ops = args.ops;
  const timeoutFor = n => Math.max(300000, n * 400);
  const base = { ...args, createdFull: true };
  let result;
  if (ops.length <= chunk || args.dryRun) {
    result = await call(base, { timeoutMs: timeoutFor(ops.length) });
  } else {
    const s = await session();
    if (!versionAtLeast(s?.addinVersion, '3.1'))
      throw Error(`Пакет из ${ops.length} операций делится на части по ${chunk}, а для этого нужен мост MasterScadaMcp 3.1+ (сейчас ${s?.addinVersion ?? 'неизвестно'}). Установите новую DLL или передайте не больше ${chunk} операций.`);
    const parts = Math.ceil(ops.length / chunk), refs = [];
    let undoSteps = 0;   // a part that changed nothing leaves no entry in the undo history
    result = { applied: 0, ops: {}, created: {}, details: [], parts, saved: false };
    for (let k = 0; k < parts; k++) {
      const slice = ops.slice(k * chunk, (k + 1) * chunk);
      let r;
      try {
        r = await call({ ...base, ops: slice, refsBase: [...refs], returnRefs: true,
          description: `${args.description ?? 'изменение проекта'} (часть ${k + 1}/${parts})` }, { timeoutMs: timeoutFor(slice.length) });
      } catch (e) {
        if (!k) throw e;
        throw Error(`${e.message} Применено частей: ${k} из ${parts} (${result.applied} операций). ${undoSteps ? `Отменить их: editor_undo steps=${undoSteps}` : 'Они ничего не изменили, отменять нечего'}.`);
      }
      if (!Array.isArray(r.refs) || r.refs.length !== slice.length) throw Error('Мост не вернул refs: обновите MasterScadaMcp.dll.');
      refs.push(...r.refs);
      if (r.undo !== false) undoSteps++;
      result.applied += r.applied ?? slice.length;
      for (const [op, n] of Object.entries(r.ops ?? {})) result.ops[op] = (result.ops[op] ?? 0) + n;
      // Keys are unique within a part; a key repeated by a later part gets its id appended, nothing is overwritten.
      for (const [key, id] of Object.entries(r.created ?? {})) if (result.created[key] !== id) result.created[key in result.created ? `${key} #${id}` : key] = id;
      for (const c of ['bindConverters', 'linkConverters', 'updated', 'kept', 'existingLinks', 'createdNew']) result[c] = (result[c] ?? 0) + (r[c] ?? 0) || undefined;
      // "#k: …" is already the number in the whole batch: the add-in counts from refsBase. Only details are numbered per part.
      for (const w of r.warnings ?? []) if ((result.warnings ??= []).length < 10 && !result.warnings.includes(w)) result.warnings.push(w);
      result.detailsTotal = (result.detailsTotal ?? 0) + (r.detailsTotal ?? r.details?.length ?? 0);
      if (r.results) (result.results ??= []).push(...r.results);
      for (const d of r.details ?? []) if (result.details.length < 10) result.details.push({ ...d, k: d.k + k * chunk });
    }
    result.undoSteps = undoSteps;
    if (!Object.keys(result.created).length) delete result.created;
    if (result.detailsTotal <= result.details.length) delete result.detailsTotal;
    result.details = result.details.length ? result.details : undefined;
  }
  if (result && typeof result === 'object' && !Array.isArray(result)) {
    delete result.refs;
    if (result.undo !== false) delete result.undo;   // false is worth saying: there is nothing to undo
    const fresh = result.createdNew;
    delete result.createdNew;
    const created = result.created;
    const count = created ? Object.keys(created).length : 0;
    delete result.createdTruncated;
    if (createdFile && created) {
      const total = await writeCreated(createdFile, created, createdMode);
      result.createdFile = path.resolve(createdFile);
      if (createdMode === 'merge') result.createdFileTotal = total;
    }
    // quiet: counters only (errors still come as errors).
    if (quiet) { delete result.details; delete result.detailsTotal; }
    if (count) {
      // upsert: elements that were already there are in the {key: id} map too, but nothing was created for them.
      result.createdCount = fresh ?? Math.max(0, count - (result.updated ?? 0) - (result.kept ?? 0));
      if (quiet || createdFile) delete result.created;
      else if (count > CREATED_INLINE) {
        result.created = Object.fromEntries(Object.entries(created).slice(0, CREATED_INLINE));
        result.createdTruncated = `показаны ${CREATED_INLINE} из ${count}; полный список — createdFile`;
      }
    }
  }
  return result;
}
