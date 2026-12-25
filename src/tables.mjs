import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { createHash } from 'node:crypto';
import { realpath, readdir, writeFile } from 'node:fs/promises';
import { parse } from 'csv-parse/sync';
import { stringify } from 'csv-stringify/sync';
import iconv from 'iconv-lite';
import { inside, readLimited } from './files.mjs';

const root = process.env.MS4_EXCHANGE || fileURLToPath(new URL('../exchange/', import.meta.url));
function checkName(name) {
  if (!/^[^<>:"/\\|?*\x00-\x1f]{1,160}\.csv$/iu.test(name) || /^(?:con|prn|aux|nul|com[1-9¹²³]|lpt[1-9¹²³])(?:\.|$)/i.test(name))
    throw Error('Укажите простое имя CSV в папке обмена');
}
export async function listTables() {
  return (await readdir(root, { withFileTypes: true })).filter(e => e.isFile() && /\.csv$/i.test(e.name)).map(e => e.name);
}
async function table(name) {
  checkName(name);
  const raw = await readLimited(await inside(root, name), 16 * 1024 * 1024);
  const sha256 = createHash('sha256').update(raw).digest('hex');
  const encoding = raw.subarray(0,2).equals(Buffer.from([255,254])) ? 'utf16le' :
    raw.subarray(0,2).equals(Buffer.from([254,255])) ? 'utf16be' :
    (() => { try { new TextDecoder('utf-8', {fatal:true}).decode(raw); return 'utf8'; } catch { return 'win1251'; } })();
  const bom = encoding.startsWith('utf16') || raw.subarray(0,3).equals(Buffer.from([239,187,191]));
  const content = iconv.decode(raw, encoding);
  const candidates = [';', '\t', ','].map(delimiter => {
    try { return { delimiter, width: parse(content, { delimiter, to: 1 })[0]?.length || 0 }; }
    catch { return { delimiter, width: 0 }; }
  }).sort((a,b) => b.width - a.width);
  const delimiter = candidates[0].delimiter;
  const rows = parse(content, { delimiter, relax_column_count: true });
  if (!rows.length) throw Error('Пустой CSV');
  const eol = content.match(/\r\n|\n|\r/)?.[0] || '\r\n';
  return { sha256, rows, encoding, bom, delimiter, eol, finalEol: content.endsWith(eol) };
}
export async function inspectTable({ file, offset = 0, limit = 25, query = '' }) {
  const t = await table(file);
  const q = query.toLowerCase(), matches = [];
  let total = 0;
  for (let i = 1; i < t.rows.length; i++) {
    if (!t.rows[i].some(v => v.toLowerCase().includes(q))) continue;
    if (total >= offset && matches.length < limit) matches.push({ row: i, values: t.rows[i] });
    total++;
  }
  return { sha256: t.sha256, columns: t.rows[0], total, matches };
}
export async function patchTable({ file, output, sha256, edits }) {
  checkName(output);
  const t = await table(file);
  if (sha256 !== t.sha256) throw Error('Исходный файл изменился. Повторите project_table_read.');
  const seen = new Set();
  for (const { row, column, expected, value } of edits) {
    const key = row + ':' + column;
    if (row < 1 || column < 0 || seen.has(key) || t.rows[row]?.[column] !== expected)
      throw Error('Ячейка отсутствует, повторяется или не совпадает с ожидаемым значением: ' + key);
    seen.add(key);
    t.rows[row][column] = value;
  }
  const content = stringify(t.rows, { delimiter: t.delimiter, record_delimiter: t.eol, eof: t.finalEol });
  const data = iconv.encode(content, t.encoding, { addBOM: t.bom });
  if (iconv.decode(data, t.encoding) !== content) throw Error('Новое значение нельзя представить в исходной кодировке');
  await writeFile(path.join(await realpath(root), output), data, { flag: 'wx' });
  return { output, changedCells: edits.length, appliedToProject: false };
}
