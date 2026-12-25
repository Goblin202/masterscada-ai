import { test } from 'node:test';
import assert from 'node:assert/strict';
import { index, runAudit, CHECKS } from '../src/audit.mjs';

const P = 'Система.АРМ 1.Протоколы';
const item = (id, path, type, p = {}, l = []) => ({ id, path, type: type.startsWith('MasterSCADA.') || type === 'GroupItem' ? type : 'MasterSCADA.' + type, p, l });
const dump = [
  item(1, `${P}.TGW_21_502_VK`, 'System.Protocol'),
  item(2, `${P}.TGW_21_502_VK.V13`, 'System.IOModule'),
  item(3, `${P}.TGW_21_502_VK.V13.Настройки.Настройки связи.IP адрес`, 'System.Setting', { 'MasterSCADA.Var.InitialValue': '192.168.0.45' }),
  item(4, `${P}.TGW_21_502_VK.V13.Настройки.Настройки связи.IP port`, 'System.Setting', { 'MasterSCADA.Var.InitialValue': '502' }),
  item(5, `${P}.TGW_21_502_VK.V13.RUN`, 'System.Channel', { 'MasterSCADA.Channel.UseScaling': true }),
  item(6, `${P}.TGW_21_502_VK.V13.RUN.Вход`, 'Attribute', { 'MasterSCADA.Var.Type': 'SYSTEM_INT_PARAM' }, ['MasterSCADA.ReadValue|Backward|21|Объекты.VK.V28.RUN']),
  item(7, `${P}.TGW_21_502_VK.V13.FREE`, 'System.Channel'),
  item(8, `${P}.TGW_21_502_VK.V13.Отказ`, 'Attribute'),
  item(20, 'Объекты.VK.V28', 'ObjectInstance', { 'MasterSCADA.Program.DisableExecution': true }),
  item(21, 'Объекты.VK.V28.RUN', 'Attribute', { 'MasterSCADA.Var.Type': 'BOOL', EventOn: '', EventOnPriority: 290 }, ['MasterSCADA.ReadValue|Forward|6|x']),
  item(22, 'Объекты.VK.V28.A', 'Attribute', { EventOn: 'Авария', EventOnPriority: 500 }),
  item(23, 'Объекты.VK.V28.B', 'Attribute', { EventOn: 'Авария', EventOnPriority: 500 }),
  item(30, 'Объекты.VK.Ресурсы.Программы.CONV', 'Program.ProgramST'),
  item(40, 'Объекты.VK.Ресурсы.Окна.MAIN', 'View.ViewDeclarationInObject'),
  item(41, 'Объекты.VK.Ресурсы.Окна.MAIN.Схема.btn.События.Клик мыши.Открыть окно 1', 'View.Action.OpenWindow'),
  item(42, 'Объекты.VK.Ресурсы.Окна.MAIN.Схема.btn.События.Клик мыши.Открыть окно 1.Окно', 'View.Param'),
  item(50, 'Система.АРМ 1.Графический интерфейс.Шаблон экрана 1', 'View.Screen', {}, ['Reference|Forward|40|Объекты.VK.Ресурсы.Окна.MAIN']),
];

test('audit finds typical defect classes on a small dump', () => {
  const r = runAudit(dump, { limit: 10, priorities: [290, 490] });
  assert.equal(r.summary.protocolAddress, 1);               // TGW_21 but IP .45
  assert.deepEqual(r.samples.moduleObject, [`TGW_21_502_VK.V13 → Объекты.VK.V28`]);
  assert.equal(r.summary.moduleFault, 1);                   // «Отказ» without a link
  assert.deepEqual(r.samples.channelUnlinked, ['TGW_21_502_VK.V13.FREE']);
  assert.equal(r.summary.channelType, 1);                   // INT ↔ BOOL
  assert.equal(r.summary.scaling, 1);
  assert.equal(r.summary.disabled, 1);
  assert.ok(r.samples.messages.some(s => s.startsWith('пустой текст')));
  assert.ok(r.samples.messages.some(s => s.startsWith('приоритет 500')));
  assert.ok(r.samples.messages.some(s => s.startsWith('повтор «Авария» ×2')));
  assert.equal(r.summary.conv, 1);
  assert.equal(r.summary.openWindowTarget, 1);
  assert.deepEqual(r.samples.navigation, ['нет выхода: Объекты.VK.Ресурсы.Окна.MAIN'], 'start window counts as a way in');
  assert.match(r.report, /## channelUnlinked .*: 1/);
});

test('module names in different schemes are one device', () => {
  const ctx = index([
    item(1, `${P}.G.SHO_RO1`, 'System.IOModule'), item(2, `${P}.G.SHO_RO1.X`, 'System.Channel', {}, ['MasterSCADA.ReadValue|Backward|9|Объекты.L.LIGHT_RO1.X']),
    item(9, 'Объекты.L.LIGHT_RO1', 'Object'),
  ]);
  assert.deepEqual(CHECKS.moduleObject.run(ctx, {}), []);
});

test('messages as «Сообщения» nodes: empty text, no condition, priority', () => {
  const u = 'Объекты.П1.Ресурсы.Сообщения';
  const ctx = index([
    item(1, `${u}.Авария`, 'AlarmUsage'),
    item(2, `${u}.Авария.Сообщение`, 'Alarm.Var', { RefName: 'Message', 'MasterSCADA.Var.InitialValue': '' }),
    item(3, `${u}.Авария.Severity`, 'Alarm.Var', { DisplayName: 'Severity', 'MasterSCADA.Var.InitialValue': '400' }),
    item(4, `${u}.Авария.Active`, 'Alarm.Var', { DisplayName: 'Active' }),
    item(5, `${u}.Фильтр`, 'AlarmUsage'),
    item(6, `${u}.Фильтр.Сообщение`, 'Alarm.Var', { RefName: 'Message', 'MasterSCADA.Var.InitialValue': 'Фильтр засорён' }),
    item(7, `${u}.Фильтр.Active`, 'Alarm.Var', { DisplayName: 'Active' }, ['MasterSCADA.ReadValue|Forward|9|Объекты.П1.DI']),
  ]);
  assert.deepEqual(CHECKS.messages.run(ctx, { priorities: [290, 490] }),
    [`пустой текст: ${u}.Авария`, `нет условия (Active не связан): ${u}.Авария`, `приоритет 400 не из списка: ${u}.Авария`]);
});

test('conv: a status CONV (CASE, *_STTS) may run cyclically', () => {
  const prg = (id, path, text) => [item(id, path, 'Program.ProgramST'), item(id + 1, path + '.Алгоритм', 'Program.POUAlgoritm.ST', { 'Designer.Font.Text': text })];
  const ctx = index([
    ...prg(1, 'Объекты.A.BURR.Ресурсы.Программы.CONV', 'AL_S1 := "Авария";\r\nIF BRK_1 THEN CLR1 := "#f00"; END_IF'),
    ...prg(3, 'Объекты.A.X.Ресурсы.Программы.CONV', 'CASE INP OF 1: S := "Работа"; END_CASE'),
    ...prg(5, 'Объекты.A.Y_STTS.Ресурсы.Программы.CONV', 'S := "x";'),
    ...prg(7, 'Объекты.A.Z.Ресурсы.Программы.CONV', 'S := "CASE"; (* CASE в комментарии *)'),
  ]);
  assert.deepEqual(CHECKS.conv.run(ctx, {}), ['Объекты.A.BURR.Ресурсы.Программы.CONV (по умолчанию)', 'Объекты.A.Z.Ресурсы.Программы.CONV (по умолчанию)']);
});

test('a message text from a link is not empty; an embedded window needs no way in or out', () => {
  const ctx = index([
    item(1, 'Объекты.F.ALRM', 'Attribute', { EventOnPriority: 490 }),
    item(2, 'Объекты.F.ALRM.Настройки шкалы.Сообщение при включении', 'Scale.Var', {}, ['MasterSCADA.ReadValue|Forward|9|Объекты.F.Ресурсы.Программы.CONV.S1']),
    item(3, 'Объекты.F.B', 'Attribute', { EventOnPriority: 490 }),
    item(10, 'Объекты.F.Ресурсы.Окна.MAIN', 'View.ViewDeclarationInObject'),
    item(11, 'Объекты.F.Ресурсы.Окна.MAIN.Схема.card', 'View.ViewUsage', {}, ['Reference|Forward|12|Объекты.F.Ресурсы.Окна.CARD']),
    item(12, 'Объекты.F.Ресурсы.Окна.CARD', 'View.ViewDeclarationInObject'),
  ]);
  assert.deepEqual(CHECKS.messages.run(ctx, {}), ['пустой текст (вкл, приоритет 490): Объекты.F.B']);
  assert.deepEqual(CHECKS.navigation.run(ctx, {}), ['нет входа: Объекты.F.Ресурсы.Окна.MAIN', 'нет выхода: Объекты.F.Ресурсы.Окна.MAIN']);
});

test('deviceType: BIT in the device against a BOOL attribute (type from HasType)', () => {
  const ch = `${P}.TGW.M.DI1`;
  const ctx = index([
    item(1, ch, 'System.Channel'),
    item(2, `${ch}.Настройки.Тип данных в устройстве`, 'System.Setting', { 'MasterSCADA.Var.InitialValue': 'BIT' }),
    item(3, `${ch}.Вход`, 'Attribute', {}, ['MasterSCADA.HasType|Forward|134|Библиотеки.Стандартная.Типы данных.SYSTEM_BOOL_PARAM', 'MasterSCADA.ReadValue|Backward|9|Объекты.A.RUN']),
    item(9, 'Объекты.A.RUN', 'Attribute', {}, ['MasterSCADA.HasType|Forward|1|Библиотеки.Стандартная.Типы данных.BOOL']),
  ]);
  assert.deepEqual(CHECKS.deviceType.run(ctx, {}), ['TGW.M.DI1 BIT → Объекты.A.RUN BOOL']);
  assert.deepEqual(CHECKS.channelType.run(ctx, {}), [], 'SYSTEM_BOOL_PARAM and BOOL are the same type');
});
