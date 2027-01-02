// Live check against a running MasterSCADA editor. Runs ONLY when the open project's folder
// matches the path passed as argument (an isolated test copy). Every change is undone at the end.
//   node test/live-editor.mjs "D:\Копии\МойПроект-тест\МойПроект"
import assert from 'node:assert/strict';
import path from 'node:path';
import { realpath } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js';

const expected = process.argv[2] && await realpath(process.argv[2]);
if (!expected) { console.error('Укажите путь к тестовой копии проекта.'); process.exit(2); }
const server = fileURLToPath(new URL('../src/server.mjs', import.meta.url));
const client = new Client({ name: 'live-check', version: '3' });
await client.connect(new StdioClientTransport({ command: process.execPath, args: [server], stderr: 'inherit' }));
const timings = [];
async function call(name, args = {}) {
  const t = performance.now();
  // Pin every call to the test copy: other editors may be open at the same time.
  const r = await client.callTool({ name, arguments: { project: path.basename(expected), ...args } }, undefined, { timeout: 600000 });
  timings.push([name, Math.round(performance.now() - t)]);
  if (r.isError) throw Error(`${name}: ${r.content[0].text}`);
  try { return JSON.parse(r.content[0].text); } catch { return r.content[0].text; }   // editor_tree: JSON header + text
}

let undo = 0;
try {
  const { current } = await call('editor_status');
  assert.equal(await realpath(current.location), expected, 'Открыт не тестовый проект — отказ.');

  const windows = await call('editor_find', { kind: 'window', query: 'Объекты.', limit: 50 });
  const win = windows.rows.find(w => w.path.startsWith('Объекты.')) ?? windows.rows[0];
  const before = await call('editor_window', { id: win.id, props: false, links: false, limit: 1 });
  const button = (await call('editor_find', { kind: 'library', query: 'Кнопка', exact: true })).rows[0];
  assert.ok(button, 'В библиотеках нет окна «Кнопка»');

  const made = await call('editor_edit', { description: 'live-check', verbose: true, ops: [
    { op: 'place', parent: win.id, source: button.id, name: 'LIVE_CHECK_BTN', props: { X: 10, 'Координата Y': 10, Width: 150, Текст: 'Проверка' } },
    { op: 'copy', id: '$0', name: 'LIVE_CHECK_BTN2', props: { 'Designer.Layout.X': 200 } },
  ] });
  undo++;
  const [btn, copy] = made.results;
  assert.equal(btn.set.Текст, 'Проверка');
  assert.equal(copy.set['Designer.Layout.X'], 200);

  const after = await call('editor_window', { id: win.id, props: false, links: false, offset: before.total, limit: 50 });
  assert.equal(after.total, before.total + 2);
  const shown = after.elements.find(e => e.id === btn.id);
  assert.deepEqual([shown.x, shown.y, shown.w], [10, 10, 150]);

  await assert.rejects(call('editor_edit', { ops: [
    { op: 'set', id: btn.id, props: { Текст: 'НЕ ДОЛЖНО ОСТАТЬСЯ' } },
    { op: 'rename', id: btn.id, expected: 'чужое имя', name: 'x' },
  ] }), /Пакет не применён/);
  const grid = await call('editor_get', { id: btn.id, filter: 'Текст', full: true });
  assert.equal(grid[0].props.find(p => p.name === 'Текст').value, 'Проверка', 'Откат пакета не сработал');
  const compact = (await call('editor_get', { id: btn.id, filter: 'Текст' }))[0].props;
  assert.ok(Object.values(compact).some(g => Object.values(g).includes('Проверка')), 'Компактный editor_get не содержит значения');
  const tree = await call('editor_tree', { id: win.id });
  assert.equal(typeof tree, 'string', 'editor_tree должен отдавать текст');

  // New operations: dry run must not leave anything behind.
  const dry = await call('editor_edit', { dryRun: true, verbose: true, ops: [
    { op: 'copy', id: btn.id, times: 3, step: { Y: 40 }, name: 'LIVE_DRY_{n}' },
    { op: 'set', ids: [btn.id, copy.id], props: { Текст: 'DRY' } },
    { op: 'copyprops', id: btn.id, to: copy.id, props: ['Designer.Layout.Width'] },
  ] });
  assert.equal(dry.dryRun, true);
  assert.equal(dry.results[0].copies.length, 3);
  assert.equal(dry.results[0].copies[2].set['Designer.Layout.Y'], 10 + 3 * 40);
  assert.equal((await call('editor_find', { root: win.id, query: 'LIVE_DRY' })).total, 0, 'dryRun оставил копии');
  const rows = (await call('editor_find', { root: win.id, query: 'LIVE_CHECK', props: ['Текст'], links: true })).rows;
  assert.ok(rows.some(r => r.v?.Текст === 'Проверка'), 'find props не вернул значение');
  await call('editor_links', { id: win.id, external: false });   // text or bare header when there are no links
  const same = await call('editor_compare', { a: btn.id, b: btn.id, links: true });
  assert.deepEqual([same.onlyA, same.onlyB, same.propDiffs, same.linkDiffs], [0, 0, 0, 0], 'compare с самим собой нашёл различия');
  const moved = await call('editor_compare', { a: btn.id, b: copy.id, layout: true });
  assert.ok(typeof moved === 'string' && moved.includes('Designer.Layout.X'), 'compare layout=true не увидел разных X');

  // Compact result (default) and copy without inherited links.
  const brief = await call('editor_edit', { dryRun: true, ops: [{ op: 'copy', id: btn.id, name: 'LIVE_BRIEF', links: false }] });
  assert.equal(brief.ops.copy, 1);
  assert.ok(Object.entries(brief.created ?? {}).some(([k, v]) => k.endsWith('/LIVE_BRIEF') && v > 0), 'краткий ответ без created'); // keys "<parent id>/<name>" since 3.3
  assert.equal(brief.results, undefined);

  // 3.1: action, style, clear by mask, "$n.path", quiet/createdFile, export, preview.
  const other = windows.rows.find(w => w.id !== win.id);
  const v31 = await call('editor_edit', { description: 'live-check 3.1', quiet: true, ops: [
    ...(other ? [{ op: 'action', id: btn.id, kind: 'open', target: other.id }] : []),
    { op: 'style', id: win.id, match: 'LIVE_CHECK_*', props: { Width: 160 } },
    { op: 'set', id: `${win.path}.Схема.LIVE_CHECK_BTN2`, props: { Width: 170 } },
  ] });
  undo++;
  assert.equal(v31.created, undefined, 'quiet оставил created');
  const styled = (await call('editor_window', { id: win.id, props: false, links: false, offset: before.total, limit: 50 })).elements.filter(e => e.name.startsWith('LIVE_CHECK'));
  assert.deepEqual(styled.map(e => e.w).sort(), [160, 170]);
  const cleared = await call('editor_edit', { dryRun: true, verbose: true, ops: [{ op: 'clear', id: win.id, parts: ['Схема'], match: 'LIVE_CHECK_*' }] });
  assert.equal(cleared.results[0].elements, 2);
  const os = await import('node:os');
  const exported = await call('editor_export', { root: win.id, file: path.join(os.tmpdir(), 'ms4-live-export.tsv'), depth: 2, props: ['Текст'] });
  assert.ok(exported.rows > 2);
  const png = await call('editor_preview', { id: win.id, file: path.join(os.tmpdir(), 'ms4-live-preview.png'), scale: 0.5 });
  assert.ok(png.elements >= before.total + 2 && png.width > 0, 'preview пуст');
  console.log('preview', png.file, 'overlaps', png.overlaps ?? 0);

  // 3.2: "<окно>/<имя>", image (SVG) with placement, converter on an existing window link, unset/conv in editor_get.
  const { writeFile } = await import('node:fs/promises');
  const svg = path.join(os.tmpdir(), 'ms4-live-plan.svg');
  await writeFile(svg, '<svg xmlns="http://www.w3.org/2000/svg" width="320" height="200"><rect width="320" height="200" fill="#cde"/></svg>');
  const v32 = await call('editor_edit', { description: 'live-check 3.2', verbose: true, ops: [
    { op: 'set', id: `${win.id}/LIVE_CHECK_BTN`, props: { Width: 155 } },
    { op: 'image', id: win.id, file: svg, name: 'LIVE_CHECK_SVG', place: { x: 400, y: 10, name: 'LIVE_CHECK_IMG' } },
  ] });
  undo++;
  assert.equal(v32.results[0].id, btn.id, 'адрес окно/имя указал не на тот элемент');
  const img = v32.results[1];
  assert.deepEqual([img.resource.type, img.resource.w, img.resource.h], ['svg', 320, 200]);
  const pic = (await call('editor_get', { id: img.element.id, filter: 'Изображение' }))[0];
  assert.ok(JSON.stringify(pic.props).includes('LIVE_CHECK_SVG'), 'Картинка не ссылается на ресурс');
  // Converter: on a «Текст» link of the project (3.3+ checks the target type), and as part of a repeated bind of the same parameter (dry runs).
  const conn = (await call('editor_find', { kind: 'connection', query: 'Текст', exact: true, limit: 1 })).rows[0];
  if (conn) {
    const conv = { type: 'point', map: { True: 'АВАРИЯ', False: 'НОРМА' }, default: '—' };
    const cv = await call('editor_edit', { dryRun: true, verbose: true, ops: [{ op: 'converter', id: conn.id, converter: conv }] });
    assert.ok(cv.results[0].conv.startsWith('point: True→АВАРИЯ, False→НОРМА; default=—'), cv.results[0].conv); // + " | тип выхода" since 3.3
    const ends = (await call('editor_get', { id: conn.id, links: true, filter: '-' }))[0].links;
    const from = ends.find(l => l.type === 'Scheme.InLink'), to = ends.find(l => l.type === 'Scheme.OutLink');
    if (from && to) {
      const b = await call('editor_edit', { dryRun: true, verbose: true, ops: [{ op: 'bind', id: btn.id, param: 'Текст', to: from.id, direction: 'read', converter: conv }] });
      assert.ok(b.results[0].conv?.startsWith('point: True→АВАРИЯ, False→НОРМА; default=—'), 'bind не задал конвертер');
    } else console.log('bind+converter не проверен: у привязки нет концов', JSON.stringify(ends));
  } else console.log('В проекте нет привязок окон: converter не проверен');

  // 3.8: a copied «Программы» folder stays visible to the compiler, and a full build sees the code inside it.
  const programs = (await call('editor_find', { root: 'Объекты', types: ['Program.Programs'], limit: 1 })).rows[0];
  if (programs) {
    await call('editor_edit', { description: 'live-check 3.8', ops: [
      { op: 'create', parent: 'Объекты', type: 'Object', name: 'LIVE_CHECK_OBJ' },
      { op: 'copy', id: programs.id, parent: '$0.Ресурсы', name: 'Программы', links: false },
    ] });
    undo++;
    const code = (await call('editor_find', { root: 'Объекты.LIVE_CHECK_OBJ', types: ['Program.POUAlgoritm.ST'], limit: 1 })).rows[0];
    if (code) {
      const st = await call('editor_edit', { ops: [{ op: 'st', id: code.id, text: 'LIVE_CHECK_NO_VAR := 1;\n' }] });
      undo++;
      assert.match(st.warnings.join(), /LIVE_CHECK_NO_VAR/, 'op st не сообщила об ошибке ST');
      const build = await call('editor_compile', {});
      assert.ok(!build.ok && /LIVE_CHECK_NO_VAR/.test(build.errors.join()), 'компиляция не увидела код скопированной программы');
    }
  } else console.log('В проекте нет папок «Программы»: компиляция не проверена');

  await call('editor_undo', { steps: undo }); undo = 0;
  assert.equal((await call('editor_find', { root: win.id, query: 'LIVE_CHECK' })).total, 0);

  // 3.9: reading leaves no trace, a failed script leaves no changes, a batch without effect leaves no undo entry.
  await assert.rejects(call('editor_get', { id: `${win.id}/${before.elements[0].name}#Нет такого параметра` }), /нет параметра/);
  await assert.rejects(call('editor_script', { code: `Item(${win.id}).Set("Comment", "LIVE_CHECK"); var d = new Dictionary<string, object>(); d["a"] = d; return d;` }), /нельзя передать/);
  const comment = (await call('editor_script', { readOnly: true, code: `return Item(${win.id}).Get("Comment") as string ?? "";` })).result;
  assert.ok(!comment.includes('LIVE_CHECK'), 'правка упавшего скрипта осталась');
  const mark = { ops: [{ op: 'set', id: win.id, props: { Comment: 'LIVE_CHECK' } }] };
  assert.equal((await call('editor_edit', mark)).undo, undefined);
  assert.equal((await call('editor_edit', mark)).undo, false, 'правка без изменений не должна обещать запись Undo');
  await call('editor_undo', {});
  await assert.rejects(call('editor_text', { find: 'x', replace: 'y', properties: ['RefName'] }), /служебное/);
  const swap = await call('editor_text', { find: 'а', replace: 'б', root: 'Объекты', limit: 1 });
  assert.ok(!Object.keys(swap.byProperty).some(k => /RefName|AlgoritmST|HeaderST/.test(k)), 'замена затронула бы служебные имена');
  assert.equal((await call('editor_window', { id: win.id, props: false, links: false, limit: 1 })).total, before.total);
  // 3.3+: a name taken in the parent is an error (dry run, nothing to undo).
  await assert.rejects(call('editor_edit', { dryRun: true, ops: [
    { op: 'place', parent: win.id, source: button.id, name: 'LIVE_DUP' }, { op: 'place', parent: win.id, source: button.id, name: 'LIVE_DUP' }] }), /уже есть 'LIVE_DUP'/);
  // 3.5: JSONL and ST export, audit over the whole project (read only).
  const tmp = path.join(process.env.TEMP ?? '.', 'mcp-live');
  const jl = await call('editor_export', { root: win.id, file: path.join(tmp, 'win.jsonl'), mode: 'jsonl' });
  assert.ok(jl.rows > 0 && jl.links > 0, JSON.stringify(jl));
  const st = await call('editor_export', { root: 'Библиотеки', file: path.join(tmp, 'st.txt'), mode: 'st' });
  assert.ok(st.programs > 0 && st.blocks > 0 && st.blocks + st.duplicates + (st.empty ?? 0) <= st.programs
    && (st.empty === undefined || st.blocks + st.duplicates + st.empty === st.programs), JSON.stringify(st)); // empty: 3.5.1
  const audit = await call('editor_audit', { stats: true, limit: 2 });
  assert.ok(audit.items > 1000 && audit.summary.channelUnlinked >= 0 && audit.stats.project.objects > 0, JSON.stringify(audit.summary));
  console.log('audit', JSON.stringify(audit.summary), 'st', JSON.stringify(st));
  console.log('OK', win.path);
} finally {
  if (undo) await call('editor_undo', { steps: undo }).catch(e => console.error('Не удалось отменить:', e.message));
  console.table(timings.map(([tool, ms]) => ({ tool, ms })));
  await client.close();
}
