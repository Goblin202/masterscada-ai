// Every editor_edit operation applied for real in an open TEST project, its result read back from the model, the whole thing
// compiled, then undone. Usage: node test/live-ops.mjs "<folder of the test project>"
import assert from 'node:assert/strict';
import os from 'node:os';
import path from 'node:path';
import { writeFile } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js';

const expected = process.argv[2];
if (!expected) throw Error('Укажите папку тестового проекта, открытого в редакторе.');
const client = new Client({ name: 'live-ops', version: '1.0' });
await client.connect(new StdioClientTransport({ command: process.execPath, args: [fileURLToPath(new URL('../src/server.mjs', import.meta.url))], stderr: 'inherit' }));
const raw = async (name, args = {}) => {
  const r = await client.callTool({ name, arguments: args }, undefined, { timeout: 300000 });
  if (r.isError) throw Error(`${name}: ${r.content[0].text}`);
  return JSON.parse(r.content[0].text);
};

let undo = 0, failed = 0;
const ROOT = 'Объекты.LIVE_OPS', W = `${ROOT}.Ресурсы.Окна.MAIN`, HMI = 'Библиотеки.HMI.Окна.';
const edit = async (ops, more = {}) => { const r = await raw('editor_edit', { description: 'live-ops', backup: false, ops, ...more }); if (!more.dryRun && r.undo !== false) undo++; return r; };
const model = async code => (await raw('editor_script', { readOnly: true, code })).result;
// External value links of an item as "Тип→путь" seen from it.
const links = item => model(`var i = Item("${item}"); return i.LinksExceptOwn.Select(l => l.LinkType.TypeName.Replace("MasterSCADA.", "") + (l.GetDirection(i) == LinkDirection.Forward ? "→" : "←") + l.GetOtherItem(i)?.FullName.Replace("${ROOT}.", "")).Where(x => !x.StartsWith("Reference") && !x.StartsWith("HasScale")).OrderBy(x => x).ToList();`);
const step = async (name, fn) => {
  try { await fn(); console.log('ok  ', name); }
  catch (e) { failed++; console.log('СБОЙ', name, '\n     ', e.message.split('\n').slice(0, 14).join('\n      ')); }
};

const status = (await raw('editor_status')).current;
assert.equal(path.resolve(status.location).toLowerCase(), path.resolve(expected).toLowerCase(), 'открыт другой проект');
assert.equal(status.unsaved, false, 'в проекте есть несохранённые изменения: тест не запускается');
try {
  await step('create: объекты, атрибуты, окна', async () => {
    const attr = (parent, name) => ({ op: 'create', parent, type: 'Attribute', name });
    const r = await edit([
      { op: 'create', parent: 'Объекты', type: 'Object', name: 'LIVE_OPS' },
      ...['A', 'B', 'C'].map(name => ({ op: 'create', parent: '$0', type: 'Object', name })),
      attr('$1', 'X'), attr('$1', 'Y'), attr('$2', 'X'), attr('$2', 'Y2'), attr('$3', 'RX'), attr('$3', 'RY'), attr('$0', 'CMD'),
      { op: 'create', parent: '$0.Ресурсы', type: 'View.ViewDeclarationInObjects', name: 'Окна' },
      { op: 'create', parent: '$11', type: 'View.ViewDeclarationInObject', name: 'MAIN' },
      { op: 'create', parent: '$11', type: 'View.ViewDeclarationInObject', name: 'SECOND' },
    ]);
    assert.equal(r.applied, 14);
    assert.equal(await model(`return Item("${ROOT}").All().Count(i => i.ItemType.TypeName == "MasterSCADA.Attribute" && i.Parent.DisplayName.Length == 1);`), 6);
  });
  await step('link: связь ReadValue с конвертером', async () => {
    await edit([{ op: 'link', source: `${ROOT}.C.RX`, target: `${ROOT}.A.X`, type: 'ReadValue' },
      { op: 'link', source: `${ROOT}.C.RY`, target: `${ROOT}.A.Y`, type: 'ReadValue' }]);
    assert.deepEqual(await links(`${ROOT}.C.RX`), ['ReadValue→A.X']);
    assert.deepEqual(await links(`${ROOT}.A.X`), ['ReadValue←C.RX']);
  });
  await step('relink: перенос связей на другую ветку с map', async () => {
    await edit([{ op: 'relink', root: `${ROOT}.C`, from: `${ROOT}.A`, to: `${ROOT}.B`, map: { Y: 'Y2' } }]);
    assert.deepEqual(await links(`${ROOT}.C.RX`), ['ReadValue→B.X']);
    assert.deepEqual(await links(`${ROOT}.C.RY`), ['ReadValue→B.Y2']);
    assert.deepEqual(await links(`${ROOT}.A.X`), []);
  });
  await step('relink copy: новые связи, старые остаются', async () => {
    await edit([{ op: 'relink', root: `${ROOT}.C`, from: `${ROOT}.B`, to: `${ROOT}.A`, map: { Y2: 'Y' }, copy: true }]);
    assert.deepEqual(await links(`${ROOT}.C.RX`), ['ReadValue→A.X', 'ReadValue→B.X']);
    await raw('editor_undo'); undo--;
    assert.deepEqual(await links(`${ROOT}.C.RX`), ['ReadValue→B.X']);
  });
  await step('copy remap / links:false', async () => {
    await edit([{ op: 'copy', id: `${ROOT}.C`, name: 'D', remap: { [`${ROOT}.B`]: `${ROOT}.A`, [`${ROOT}.B.Y2`]: `${ROOT}.A.Y` } }, { op: 'copy', id: `${ROOT}.C`, name: 'E', links: false }]);
    assert.deepEqual(await links(`${ROOT}.D.RX`), ['ReadValue→A.X']);
    assert.deepEqual(await links(`${ROOT}.D.RY`), ['ReadValue→A.Y'], 'уточнение ветки в remap не сработало');
    await assert.rejects(edit([{ op: 'copy', id: `${ROOT}.C`, name: 'F', remap: { [`${ROOT}.B`]: `${ROOT}.A` } }]), /нет элемента 'Y2'/);
    assert.deepEqual(await links(`${ROOT}.E.RX`), []);
    assert.deepEqual(await links(`${ROOT}.C.RX`), ['ReadValue→B.X'], 'оригинал изменился');
  });
  await step('copy times/step: ряд с номерами', async () => {
    const r = await edit([{ op: 'copy', id: `${ROOT}.E.RX`, name: 'N{n}', times: 3 }]);
    assert.equal(r.createdCount, 3);
    assert.deepEqual(await model(`return Item("${ROOT}.E").Kids().Where(k => k.DisplayName.StartsWith("N")).Select(k => k.DisplayName).OrderBy(x => x).ToList();`), ['N1', 'N2', 'N3']);
  });
  await step('unlink', async () => {
    await edit([{ op: 'unlink', source: `${ROOT}.C.RY`, target: `${ROOT}.B.Y2`, type: 'ReadValue' }]);
    assert.deepEqual(await links(`${ROOT}.C.RY`), []);
  });
  await step('converter на связи атрибута: задать и убрать', async () => {
    const conv = () => model(`return Item("${ROOT}.C.RX").Get("MasterSCADA.Var.Convertation")?.ToString() ?? "";`);
    await edit([{ op: 'converter', id: `${ROOT}.C.RX`, converter: { type: 'linear', points: [[0, 0], [100, 10]] } }]);
    assert.match(await conv(), /"ConverterType":\s*2|linear|Linear/);
    await edit([{ op: 'converter', id: `${ROOT}.C.RX`, converter: { type: 'none' } }]);
    assert.doesNotMatch(await conv(), /"ConverterType":\s*2/);
  });
  await step('move: атрибут в другой объект, связь сохраняется', async () => {
    await edit([{ op: 'move', id: `${ROOT}.D.RX`, parent: `${ROOT}.A` }]);
    assert.deepEqual(await links(`${ROOT}.A.RX`), ['ReadValue→A.X']);
    assert.equal(await model(`return Item("${ROOT}.D").Kid("RX") == null;`), true);
  });
  await step('copyprops', async () => {
    await edit([{ op: 'set', id: `${ROOT}.A.X`, props: { Comment: 'образец' } }, { op: 'copyprops', id: `${ROOT}.A.X`, to: [`${ROOT}.B.X`, `${ROOT}.B.Y2`], props: ['Comment'] }]);
    assert.deepEqual(await model(`return new[] { "X", "Y2" }.Select(n => Item("${ROOT}.B").Kid(n).Get("Comment")).ToList();`), ['образец', 'образец']);
  });
  await step('instance + order: экземпляр типа библиотеки', async () => {
    const type = (await raw('editor_find', { root: 'Библиотеки.BaseObjects', types: ['Object'], limit: 1, query: 'Насос', exact: true })).rows[0];
    const src = `Библиотеки.BaseObjects.${type.path}`;
    await edit([{ op: 'instance', parent: ROOT, source: src, name: 'PUMP' }]);
    assert.equal(await model(`return Item("${ROOT}.PUMP").ItemType.TypeName;`), 'MasterSCADA.ObjectInstance');
    assert.equal(await model(`var i = Item("${ROOT}.PUMP"); return i.FollowLink("Reference", true).Any(x => x.Id == ${type.id});`), true);
    const order = `var t = Item(${type.id}).Kids().Select(k => k.RefName).ToList(); var i = Item("${ROOT}.PUMP").Kids().Select(k => k.RefName).Where(t.Contains).ToList(); return string.Join(",", i) == string.Join(",", t.Where(i.Contains));`;
    assert.equal(await model(order), true, 'порядок детей не как в типе');
    await edit([{ op: 'order', id: `${ROOT}.PUMP`, source: src }], { dryRun: true });
  });
  await step('delete: предупреждает об оборванной связи', async () => {
    const r = await edit([{ op: 'delete', id: `${ROOT}.B`, expected: 'B' }]);
    assert.match(r.warnings?.join() ?? '', /обрывает внешние связи \(1\).*C\.RX/);
    assert.deepEqual(await links(`${ROOT}.C.RX`), []);
  });

  // ---------- windows ----------
  let win;
  await step('place: кнопка, тексты, тренд, журнал, вкладки', async () => {
    const at = (x, y, w, h) => ({ X: x, Y: y, Width: w, Height: h });
    await edit([
      { op: 'place', parent: W, source: HMI + 'Диалог.Кнопка', name: 'btn', props: { ...at(10, 10, 100, 30), Текст: 'Пуск' } },
      { op: 'copy', id: '$0', name: 'btn{n}', times: 3, step: { X: 110 } },
      { op: 'place', parent: W, source: HMI + 'Диалог.Текст', name: 'txt', props: at(10, 50, 100, 20) },
      { op: 'place', parent: W, source: HMI + 'Диалог.Текст', name: 'txt_keep', props: at(120, 50, 100, 20) },
      { op: 'place', parent: W, source: HMI + 'Панели.Панель вкладок', name: 'tabs', props: at(10, 100, 600, 300) },
      { op: 'place', parent: W, source: HMI + 'Контролы.Журнал', name: 'journal', props: at(10, 420, 600, 200) },
    ]);
    win = (await raw('editor_window', { id: W, props: false, links: false }));
    assert.deepEqual(win.elements.map(e => e.name).sort(), ['btn', 'btn1', 'btn2', 'btn3', 'journal', 'tabs', 'txt', 'txt_keep']);
    assert.deepEqual(win.elements.filter(e => /^btn\d/.test(e.name)).map(e => e.x), [120, 230, 340]);
  });
  const el = name => `${win.id}/${name}`;
  await step('tab + place во вкладку + pens', async () => {
    const r = await edit([
      { op: 'tab', id: el('tabs'), name: 'T1', title: 'Тренды' },
      { op: 'place', parent: '$0', source: HMI + 'Контролы.Тренд', name: 'trend' },
      { op: 'pens', id: '$1', replace: true, pens: [{ to: `${ROOT}.A.X`, name: 'P1', color: 'Red', min: 0, max: 5, unit: 'м' }, { to: `${ROOT}.A.Y`, name: 'P2' }] },
    ]);
    const trend = Object.values(r.created).at(-1);
    const pens = await model(`var t = Item(${trend}); return t.All().Where(i => i.ItemType.TypeName.EndsWith("ArrayField") && i.Parent.DisplayName == "Перья").Select(i => i.DisplayName).ToList();`);
    assert.deepEqual(pens, ['P1', 'P2']);
    assert.ok((await model(`return Item("${ROOT}.A.X").LinksExceptOwn.Count(l => l.LinkType.TypeName == "Scheme.InLink");`)) >= 1, 'перо не привязано');
    await edit([{ op: 'pens', id: trend, replace: true, pens: [{ to: `${ROOT}.A.Y`, name: 'ONLY' }] }]);
    assert.deepEqual(await model(`return Item(${trend}).All().Where(i => i.ItemType.TypeName.EndsWith("ArrayField") && i.Parent.DisplayName == "Перья").Select(i => i.DisplayName).ToList();`), ['ONLY']);
  });
  await step('filters: фильтр журнала с двумя условиями', async () => {
    await edit([{ op: 'filters', id: el('journal'), replace: true, filters: [{ name: 'Аварии', canDisable: true, combine: 'И',
      conditions: [{ field: 'Активность', value: 'True' }, { field: 'Приоритет', compare: '>=', value: 700 }] }] }]);
    const f = await model(`return Item(${win.id}).All().First(i => i.DisplayName == "journal").All().Where(i => i.ItemType.TypeName.EndsWith("ArrayField")).Select(i => i.Parent.RefName + ":" + i.DisplayName).ToList();`);
    assert.equal(f.filter(x => x.startsWith('Conditions:')).length, 2, f.join());
    assert.ok(f.some(x => x.endsWith(':Аварии')), f.join());
  });
  await step('bind: чтение, запись, конвертеры point / interval / bit', async () => {
    await edit([
      { op: 'bind', id: el('txt'), param: 'Текст', to: `${ROOT}.A.X`, direction: 'read', converter: { type: 'point', map: { 0: 'СТОП', 1: 'ПУСК' }, default: '—' } },
      { op: 'bind', id: el('btn'), param: 'Нажата', to: `${ROOT}.CMD`, direction: 'write' },
      { op: 'bind', id: el('btn1'), param: 'Видимость', to: `${ROOT}.A.Y`, direction: 'read', converter: { type: 'bit', bit: 3 } },
      { op: 'bind', id: el('btn2'), param: 'Координата X', to: `${ROOT}.A.X`, direction: 'read', converter: { type: 'interval', points: [[0, 100], [50, 200]] } },
    ]);
    const w = await raw('editor_window', { id: W, links: true });
    const all = JSON.stringify(w);
    assert.match(all, /СТОП/); assert.match(all, /ПУСК/); assert.match(all, /bit/); assert.match(all, /interval/);
    assert.match(all, /LIVE_OPS\.CMD/);
    const again = await edit([{ op: 'bind', id: el('btn'), param: 'Нажата', to: `${ROOT}.CMD`, direction: 'write' }]);
    assert.equal(again.existingLinks, 1, 'повторная привязка задвоилась');
  });
  await step('action: open, impulse, set, close', async () => {
    await edit([
      { op: 'action', id: el('btn'), kind: 'open', target: `${ROOT}.Ресурсы.Окна.SECOND` },
      { op: 'action', id: el('btn1'), kind: 'impulse', target: `${ROOT}.CMD`, props: { Длительность: '2s' } },
      { op: 'action', id: el('btn2'), kind: 'set', target: `${ROOT}.CMD`, props: { Значение: 1 } },
      { op: 'action', id: el('btn3'), kind: 'close' },
    ]);
    const kinds = await model(`var r = new List<string>(); foreach (var n in new[] { "btn", "btn1", "btn2", "btn3" }) { var e = Item(${win.schemeId}).Kid(n); r.Add(n + ":" + string.Join("+", e.All().Where(i => i.ItemType.TypeName.Contains(".View.Action.") && i.Parent.ItemType.TypeName.EndsWith("Event")).Select(i => i.ItemType.TypeName.Split('.').Last()))); } return r;`);
    console.log('       ', kinds.join('  '));
    assert.deepEqual(kinds, ['btn:OpenWindow', 'btn1:Impulse', 'btn2:SetParameter', 'btn3:CloseWindow']);
    assert.equal(await model(`return Item("${ROOT}.CMD").LinksExceptOwn.Count(l => l.LinkType.TypeName.StartsWith("Scheme."));`), 3, 'импульс, запись и кнопка должны быть привязаны к CMD');
    const again = await edit([
      { op: 'action', id: el('btn'), kind: 'open', target: `${ROOT}.Ресурсы.Окна.SECOND` },
      { op: 'action', id: el('btn1'), kind: 'impulse', target: `${ROOT}.CMD`, props: { Длительность: '2s' } },
      { op: 'action', id: el('btn2'), kind: 'set', target: `${ROOT}.CMD`, props: { Значение: 1 } },
      { op: 'action', id: el('btn3'), kind: 'close' },
    ]);
    assert.equal(again.existingLinks, 4, 'повторное действие задвоилось');
    await edit([{ op: 'action', id: el('btn1'), kind: 'impulse', target: `${ROOT}.A.Y` }]);   // another target is another action
    assert.equal(await model(`return Item(${win.schemeId}).Kid("btn1").All().Count(i => i.ItemType.TypeName == "MasterSCADA.View.Action.Impulse");`), 2);
  });
  await step('style по маске и по типу', async () => {
    const r = await edit([{ op: 'style', id: W, match: 'btn*', props: { Fill: '#FF2E7D32' } }, { op: 'style', id: W, match: { of: 'Диалог.Текст' }, props: { Width: 90 } }], { verbose: true });
    assert.equal(r.results[0].changed, 4); assert.equal(r.results[1].changed, 2);
    const w = await raw('editor_window', { id: W, props: false, links: false });
    assert.deepEqual(w.elements.filter(e => e.name.startsWith('txt')).map(e => e.w), [90, 90]);
  });
  await step('image: PNG и SVG, обновление ресурса, preserve', async () => {
    const svg = path.join(os.tmpdir(), 'ms4-live-ops.svg'), png = path.join(os.tmpdir(), 'ms4-live-ops.png');
    const draw = w => writeFile(svg, `<svg xmlns="http://www.w3.org/2000/svg" width="${w}" height="50"><rect width="${w}" height="50" fill="#cde"/></svg>`);
    await draw(200);
    await writeFile(png, Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==', 'base64'));
    const r = await edit([{ op: 'image', id: W, file: svg, name: 'PLAN', place: { x: 700, y: 10, name: 'plan' } }, { op: 'image', id: W, file: png, name: 'DOT', place: false }], { verbose: true });
    assert.deepEqual(r.results.map(x => x.resource.type), ['svg', 'png']);
    await edit([{ op: 'set', id: el('plan'), props: { X: 777 } }]);
    await draw(300);
    const u = await edit([{ op: 'image', id: W, file: svg, name: 'PLAN', place: { x: 700, y: 10, name: 'plan' }, upsert: true, preserve: ['X'] }]);
    assert.equal(u.updated, 1);
    const e = (await raw('editor_window', { id: W, props: false, links: false })).elements.find(x => x.name === 'plan');
    assert.deepEqual([e.x, e.w], [777, 300]);
    await draw(400);
    const k = await edit([{ op: 'image', id: W, file: svg, name: 'PLAN', place: { x: 1, y: 1, name: 'plan' }, upsert: 'skip' }]);
    assert.deepEqual([k.kept, k.undo], [1, false], 'skip изменил картинку');
    await assert.rejects(edit([{ op: 'image', id: W, file: svg, name: 'PLAN', place: { name: 'plan' } }]), /уже есть 'plan'/);
  });
  await step('editor_check и полная компиляция со всеми операциями', async () => {
    const check = await raw('editor_check');
    const build = await raw('editor_compile', { limit: 20 });
    const own = x => (x ?? []).filter(e => /LIVE_OPS/.test(e));
    assert.deepEqual([own(check.errors), own(build.errors)], [[], []]);
    console.log('        компиляция: ok', build.ok, 'ошибок', build.count, 'предупреждений', build.warningCount ?? 0, own(build.warnings).slice(0, 3).join(' | '));
  });
  await step('clear: маска и keep, привязки уходят вместе с элементами', async () => {
    await edit([{ op: 'clear', id: W, match: 'txt*', keep: ['*_keep'] }]);
    const w = await raw('editor_window', { id: W, props: false, links: true });
    assert.ok(!w.elements.some(e => e.name === 'txt') && w.elements.some(e => e.name === 'txt_keep'));
    assert.doesNotMatch(JSON.stringify(w), /СТОП/);
    await edit([{ op: 'clear', id: W }]);
    assert.equal((await raw('editor_window', { id: W })).total, 0);
    assert.equal(await model(`return Item(${win.id}).Kids().First(k => k.DisplayName == "Связи").Kids().Count();`), 0);
  });
} finally {
  if (undo) await raw('editor_undo', { steps: undo });
  const after = (await raw('editor_status')).current;
  const left = (await raw('editor_find', { query: 'LIVE_OPS' })).total;
  console.log(`отменено шагов: ${undo}, осталось LIVE_OPS: ${left}, unsaved: ${after.unsaved}, canUndo: ${after.canUndo}`);
  if (left || after.unsaved || after.canUndo) failed++;
  await client.close();
}
console.log(failed ? `СБОЕВ: ${failed}` : 'OK');
process.exitCode = failed ? 1 : 0;
