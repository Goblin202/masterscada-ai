import { Console } from 'node:console';
import { McpServer } from '@modelcontextprotocol/sdk/server/mcp.js';
import { StdioServerTransport } from '@modelcontextprotocol/sdk/server/stdio.js';
import { ListToolsRequestSchema } from '@modelcontextprotocol/sdk/types.js';
import { z } from 'zod';
import { MAX_OPS, prepareEdit as prepareEditOps, runEdit } from './edit.mjs';
import { editorCall, editorSession, editorSessions } from './editor.mjs';
import { mayWrite } from './files.mjs';
import { formatResult } from './format.mjs';
import { closeProject, openProject, projects } from './launch.mjs';
import { CHECKS, index as auditIndex, projectStats, readDump, runAudit, windowStats } from './audit.mjs';
import { mkdir, writeFile } from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';

// stdout belongs to MCP; libraries that log via console must go to stderr.
globalThis.console = new Console(process.stderr, process.stderr);

const instructions = `MasterSCADA 4D: правка открытого в редакторе проекта (окна, панели, элементы, свойства, привязки).
Модель: всё — элементы дерева с id. Окно (ViewType / ViewDeclarationInObject) содержит «Параметры» (размер, фон), «Схема» с графическими элементами и «Связи».
Графический элемент — ViewUsage (экземпляр окна библиотеки: кнопка, текст, изображение…), панель — ViewPanelUsage со своей «Схемой».
Порядок работы: editor_find kind=window → editor_window id props=false → editor_get id filter=... → editor_edit (одна отменяемая транзакция) → editor_save.
Новый элемент: editor_find kind=library query="Кнопка" → editor_edit op=place parent=<окно> source=<id из библиотеки> props={...}.
Копия объекта/модуля (например П10 → П38): copy или instance → editor_links (внешние связи) → editor_edit op=relink (перенос связей на копию; сначала dryRun=true) → editor_compare a=<оригинал> b=<копия> links=true map={...} для проверки. Пара объект+модуль одним пакетом: [{op:"copy", id:<модуль>, links:false}, {op:"copy", id:<объект>, remap:{"<путь модуля>":"$0"}}].
Большие пакеты (десятки операций, сгенерированные скриптом) — файлом: editor_edit opsFile="<путь к JSON>", не перепечатывая их в ops; quiet=true или createdFile — без списка созданных в ответе; больше 1000 операций сервер сам делит на транзакции, «$n» сквозные.
Текст с состояниями (АВАРИЯ/НОРМА) — один элемент: bind param="Текст" с converter {type:"point", map:{"True":"АВАРИЯ","False":"НОРМА"}}, а не два слоя с «Видимостью». Картинка на экран — op=image (SVG для планов и фонов). Элемент окна можно адресовать "<id окна>/<имя>".
Экраны: clear — очистить окно; action — событие элемента (Click → открыть окно / импульс / задать параметр); style — свойства всем элементам окна по маске имени; editor_export — дерево в файл; editor_preview — PNG раскладки окна и список наложений. Код ST — op=st с file. Перед удалением объектов: editor_text find="<имя>" limit=1 — нет ли ссылок в ST других программ.
Таблица значений (адреса каналов, настройки): editor_find root=<модуль> types=[...] props=["Адрес", ...]. Не пишите editor_script для того, что покрывают эти инструменты.
Свойства в set/props можно называть техническим именем (Designer.Layout.X) или подписью из панели свойств («Координата X»).
Изменения не пишутся на диск до editor_save; editor_undo отменяет пакет целиком.
Экономия контекста (каждый ответ остаётся в контексте до конца сессии): запрашивайте минимум — root/query/filter, небольшой limit, props=false, links=false; не читайте окно целиком ради одного элемента (editor_get по id); объединяйте правки в один editor_edit; в editor_script возвращайте только нужные поля/счётчики, не дампы. Ответы длиннее лимита обрезаются. Типы в ответах — без префикса «MasterSCADA.». Не делайте скриншоты редактора — состояние окна даёт editor_window.`;

const SERVER_VERSION = '3.9.1';
const server = new McpServer({ name: 'masterscada-4d', version: SERVER_VERSION }, { instructions });

function tool(name, description, inputSchema, fn, { readOnly = true, destructive = false } = {}) {
  server.registerTool(name, { description, inputSchema, annotations: { readOnlyHint: readOnly, destructiveHint: destructive } }, async args => {
    try {
      return { content: [{ type: 'text', text: formatResult(await fn(args)) }] };
    } catch (e) { return { isError: true, content: [{ type: 'text', text: e.message }] }; }
  });
}

// Some clients send booleans as the strings "true"/"false".
const bool = () => z.preprocess(v => v === 'true' ? true : v === 'false' ? false : v, z.boolean());
// The forms of a reference are described where a model starts from (editor_get id, the editor_edit description), not in
// each of ~60 places: tool schemas are paid for by every session.
const REF_FORMS = 'id, полный путь ("Объекты.PV.Ресурсы.Окна.PV1"), "<id>.Путь.Внутри" ("125585.Параметры"), "<id окна>/<имя элемента>" ("62261/nav_4", через / дальше — внутри панели), "<ссылка>#<параметр>" — параметр по подписи, создаётся при отсутствии ("Объекты.КНС.Авария#Сообщение при включении")';
const ref = z.union([z.number().positive(), z.string().min(1)]);
// Validated like `schema`, shown to the model as a bare description.
const brief = (schema, text) => z.unknown().superRefine((v, ctx) => {
  const r = schema.safeParse(v);
  if (!r.success) for (const i of r.error.issues) ctx.addIssue({ code: 'custom', path: i.path, message: i.message });
}).describe(text);
const project = { project: z.string().max(256).optional().describe('Имя проекта, если открыто несколько редакторов') };
const page = { offset: z.number().int().min(0).optional(), limit: z.number().int().min(1).max(1000).optional() };
const isScalar = v => v === null || ['string', 'number', 'boolean'].includes(typeof v);
const props = z.record(z.string(), z.unknown().refine(isScalar, 'Значение свойства — строка, число, true/false или null'));
const call = (method, opts) => ({ project: p, ...args }) => editorCall(method, args, { project: p, ...opts });
// Set below, after the op schema: merges opsFile into ops and inlines st file contents.
let prepareEdit;

tool('editor_status', 'Открытый в редакторе проект: имя, путь, число элементов, только чтение, есть ли что отменить. bridge — версия моста (opsNotInServer/opsNotInBridge — операции, которых не знает сервер или мост). Открыто несколько редакторов — их список. Редактор не запущен — code EDITOR_NOT_RUNNING без ошибки.',
  project, async ({ project: p }) => {
    const sessions = await editorSessions();
    const editors = sessions.length > 1 ? sessions : undefined;   // one editor is described by current
    try {
      const current = await editorCall('status', {}, { project: p });
      // The DLL and this server are installed separately: say which editor_edit ops one has and the other lacks.
      if (Array.isArray(current?.ops)) {
        const mine = op.options.map(o => o.shape.op.value);
        const notInServer = current.ops.filter(x => !mine.includes(x)), notInBridge = mine.filter(x => !current.ops.includes(x));
        if (notInServer.length) current.opsNotInServer = `${notInServer.join(', ')} — есть в мосте, схема этого сервера их не знает: перезапустить MCP-сервер`;
        if (notInBridge.length) current.opsNotInBridge = `${notInBridge.join(', ')} — нет в установленном мосте: поставить новую DLL`;
        current.server = SERVER_VERSION;
        delete current.ops;
      }
      return { editors, current };
    }
    catch (e) { if (!e.code) throw e; return { editors: sessions, current: null, code: e.code }; }
  });

tool('editor_project', 'Проекты на этом ПК: list — список папки Projects (размер, дата, открыт ли), open — открыть проект в новом окне редактора (запускает редактор сам, мышь не нужна; уже открытый не дублирует), close — закрыть окно с проектом. Есть несохранённые изменения — close требует save=true или discard=true.',
  { action: z.enum(['list', 'open', 'close']), project: z.string().max(1024).optional().describe('Имя проекта или путь к его папке; для close — имя открытого'),
    save: bool().optional(), discard: bool().optional().describe('close: закрыть, потеряв несохранённые изменения') },
  ({ action, project: p, save, discard }) => action === 'list' ? projects() : action === 'open' ? openProject(p) : closeProject(p, { save, discard }),
  { readOnly: false, destructive: true });

tool('editor_find', 'Быстрый поиск элементов проекта. query — подстрока имени (с точкой — подстрока полного пути). kind: window — все окна, element — элементы на схемах, panel, connection — привязки, library — окна библиотек для вставки (кнопки, тексты, индикаторы). Строки: id, type, path (имя — последний сегмент пути; при root путь относительно root). limit по умолчанию 50.',
  { ...project, query: z.string().max(1024).optional(), kind: z.enum(['window', 'element', 'panel', 'connection', 'library']).optional(),
    types: z.array(z.string().max(256)).max(50).optional().describe('Типы элементов: полное (MasterSCADA.View.ViewUsage), как в ответах (View.ViewUsage) или последнее слово (ViewUsage), регистр не важен'),
    root: ref.optional().describe('Искать только внутри этого элемента'), exact: bool().optional(), path: bool().optional(),
    props: z.array(z.string().max(512)).max(30).optional().describe('Добавить в каждую строку значения этих свойств (v) — имя или подпись; таблица настроек каналов, адресов и т.п. одним вызовом; WindowGeometry — контур «Полигона» в координатах окна'),
    links: bool().optional().describe('Добавить внешние связи каждого элемента (l), без ссылок на библиотеки'), ...page },
  call('find'));

tool('editor_links', 'Связи ветки одним вызовом, текст: «элемент -Тип-> другой» или «элемент <-Тип- другой»; «.» — сам корень, «~» — элемент внутри ветки. По умолчанию только внешние связи (external=false — все), без ссылок на библиотеки (library=true — с ними). to — только связи с элементами внутри to. Перед relink и для проверки привязок копии.',
  { ...project, id: ref, external: bool().optional(), library: bool().optional(),
    connections: bool().optional().describe('false — без привязок окон (View.Connection)'),
    to: ref.optional(), types: z.array(z.string().max(256)).max(20).optional().describe('Типы связей, например ReadValue'), ...page },
  call('links'));

tool('editor_compare', 'Сравнить две ветки (объект и его копию, два модуля, два окна) по относительным путям. Текст: «-A путь» — только в a, «+B путь» — только в b, «~ путь | свойство: a => b» — разные сохранённые свойства, «L-A/L+B путь связь» — разные внешние связи (links=true).',
  { ...project, a: ref, b: ref, props: bool().optional().describe('Сравнивать свойства (по умолчанию да)'),
    links: bool().optional().describe('Сравнивать внешние связи'),
    map: z.record(z.string(), z.string()).optional().describe('Замена префиксов путей связей a перед сравнением: {"…VK011_TEMP.P10": "…VK011_TEMP.P38"}'),
    skip: z.array(z.string().max(256)).max(20).optional().describe('Не заходить в дочерние с такими именами, например ["Схема","Связи"]'),
    layout: bool().optional().describe('Учитывать координаты/размеры'), limit: z.number().int().min(1).max(5000).optional() },
  call('compare'));

tool('editor_tree', 'Дочерние элементы до глубины depth (по умолчанию 1). Без id — корень проекта. Ответ — текст, строка на элемент: «id имя :тип [число детей]», отступ = глубина. Большие ветки смотрите по уровням, а не depth=3+.',
  { ...project, id: ref.optional(), depth: z.number().int().min(0).max(20).optional(), limit: z.number().int().min(1).max(5000).optional() },
  call('tree'));

tool('editor_window', 'Содержимое окна или панели одним вызовом: параметры окна (размер, фон), элементы схемы с координатами x/y/w/h, заданными свойствами (props), значениями параметров (params), вложенными элементами панелей (items) и привязками (links). type элемента не указан = ViewUsage. id может указывать на окно или любой элемент внутри него. total — число элементов верхнего уровня; страницы — offset/limit (при неполной странице links только для показанных элементов).',
  { ...project, id: ref, props: bool().optional().describe('false — без props, только геометрия и params'),
    links: bool().optional().describe('false — без привязок'),
    offset: z.number().int().min(0).optional().describe('Пропустить элементов верхнего уровня'),
    limit: z.number().int().min(1).max(5000).optional().describe('Максимум элементов, включая вложенные (по умолчанию 500)') },
  call('window'));

tool('editor_get', 'Свойства элементов как в панели свойств редактора, текущие (в т.ч. унаследованные) значения: props = {категория: {подпись: значение}}, ro — подписи только для чтения. Подписи принимает editor_edit set; повторяющаяся подпись дана как «Подпись [Тех.Имя]». Почти всегда задавайте filter — подстрока имени/подписи/категории. full=true — старый подробный формат с техническими именами; raw=true — только явно сохранённые свойства (тех. имена). links/children — связи и дочерние. unset — параметры элемента библиотеки, ещё не показанные в панели (задаются set по подписи); conv — конвертер, если это привязка.',
  { ...project, id: ref.optional().describe(REF_FORMS), ids: z.array(ref).max(200).optional(), filter: z.string().max(256).optional(),
    raw: bool().optional(), full: bool().optional(), links: bool().optional(), children: bool().optional(),
    names: bool().optional().describe('Только подписи без значений: {категория: "подпись; …"} и unset — дешёвая разведка тренда/журнала перед set') },
  call('get'));

const value_ = z.unknown().refine(isScalar, 'Строка, число, true/false или null');
const converter = z.union([z.string().max(65536).describe('Готовый JSON MasterSCADA.Var.Convertation'), z.object({
  type: z.enum(['point', 'linear', 'interval', 'bit', 'none']).optional().describe('point — точечная (таблица, по умолчанию), linear — линейная, interval — интервальная, bit — битовая'),
  map: z.record(z.string(), value_).optional().describe('Точки «из → в»: {"True": "АВАРИЯ", "False": "НОРМА"}'),
  points: z.array(z.array(value_).length(2)).max(500).optional().describe('Точки по порядку: [[0, 135], [100, 35]] — для linear/interval'),
  default: value_.optional().describe('Значение, если ни одна точка не подошла'), format: z.string().max(256).optional().describe('Формат значения'),
  bit: z.number().int().min(0).max(63).optional() })]).describe('Конвертер связи');
const sameConverter = text => brief(converter, text);
const upsert = z.union([bool(), z.enum(['update', 'skip'])]).optional()
  .describe('Элемент с таким name уже есть: update/true — обновить props (не дублировать), skip — не трогать');
const preserve = z.array(z.string().max(512)).max(100).optional()
  .describe('Свойства, которые не перезаписывать у существующего элемента: ["X","Y","Width","Height","Геометрия"]');
const op = z.discriminatedUnion('op', [
  z.strictObject({ op: z.literal('set'), id: ref.optional(), ids: z.array(ref).min(1).max(1000).optional().describe('Те же props сразу многим элементам'),
    props: props.describe('{"Designer.Layout.X": 100, "Текст": "Пуск"} — имя или подпись свойства'),
    expected: props.optional().describe('Текущие значения для защиты от гонки') }),
  z.strictObject({ op: z.literal('rename'), id: ref, name: z.string().min(1).max(512), expected: z.string().optional(),
    updateSt: bool().optional().describe('true — заменить имя и в коде ST, который на него ссылается (редактор сам этого не делает; без ключа — предупреждение)') }),
  z.strictObject({ op: z.literal('place'), parent: ref.describe('Окно, панель или её «Схема»'), source: ref.describe('Окно библиотеки (editor_find kind=library)'),
    name: z.string().max(512).optional(), props: props.optional(), upsert, preserve }),
  z.strictObject({ op: z.literal('copy'), id: ref, parent: ref.optional().describe('По умолчанию тот же родитель'), name: z.string().max(512).optional().describe('При times>1: {n} — номер копии'), props: props.optional(),
    times: z.number().int().min(1).max(200).optional().describe('Сколько копий'),
    step: z.record(z.string(), z.number()).optional().describe('Сдвиг числовых свойств на каждую копию, например {"Y": 40}'),
    links: bool().optional().describe('false — убрать внешние связи, унаследованные копией от оригинала (кроме библиотеки и Reference); например копия канала без связей с атрибутами оригинала'),
    remap: z.record(z.string(), ref).optional().describe('Перенести связи копии с ветки-ключа на ту же относительную точку в ветке-значении: копия объекта, связанная с модулем-оригиналом, → с копией модуля {"Система.АРМ 1.Протоколы.LIGHT.LIGHT_12341": "$0"}') }),
  z.strictObject({ op: z.literal('st'), id: ref.describe('ST-алгоритм или программа/объект, в котором он один'),
    text: z.string().max(1048576).optional(), file: z.string().max(1024).optional().describe('UTF-8 файл с кодом вместо text'),
    autoLocals: bool().optional().describe('Создать в «Локальные» недостающие экземпляры ФБ по именам <ФБ>_<n> из кода (TON_1 → ссылка на ФБ TON)') })
    .describe('Записать код ST (Designer.Font.Text), переводы строк → \\r\\n. MasterSCADA.Program.AlgoritmST не трогать: служебное, не откатывается'),
  z.strictObject({ op: z.literal('instance'), parent: ref.describe('Куда, например Объекты.VENTILATION'), source: ref.describe('Тип/объект библиотеки'),
    type: z.string().max(512).optional().describe('Тип экземпляра; по умолчанию как у существующих экземпляров (ObjectInstance для объектов)'),
    name: z.string().max(512).optional(), props: props.optional() }),
  z.strictObject({ op: z.literal('copyprops'), id: ref.describe('Откуда'), to: z.union([ref, z.array(ref).min(1).max(1000)]),
    props: z.array(z.string().max(512)).max(100).optional().describe('Технические имена сохранённых свойств (суффикс достаточен: Convertation); без props — все сохранённые, кроме служебных') }),
  z.strictObject({ op: z.literal('relink'), from: ref.describe('Ветка, чьи элементы сейчас на концах связей'), to: ref.describe('Ветка-замена с теми же относительными путями'),
    root: ref.optional().describe('Чьи связи просматривать (по умолчанию from). Например root=модуль P38, from=объект P10, to=объект P38'),
    map: z.record(z.string(), z.string()).optional().describe('Переименования относительных путей: {"AI_WTR_VLV": "AI_EH_PWR"}'),
    skip: z.array(z.string().max(512)).max(500).optional().describe('Относительные пути внутри from, которые не трогать'),
    types: z.array(z.string().max(256)).max(20).optional(), copy: bool().optional().describe('true — добавить новые связи, старые оставить'),
    connections: bool().optional().describe('false — не трогать привязки окон') }),
  z.strictObject({ op: z.literal('create'), parent: ref, type: z.string().min(1).max(512).describe('Тип элемента; префикс MasterSCADA. можно опустить. Узлы, которые редактор не создаёт (Program.Programs, View.ViewDeclarationInObjects в «Ресурсы», Program.FunctionBlocks, View.StandartThemes), делаются копией самого маленького существующего с очисткой (в ответе via, copied, removed; после dryRun с копией окон — warnings: перезапустить редактор перед компиляцией)'),
    name: z.string().max(512).optional(), props: props.optional().describe('Для атрибута со scale: «Сообщение при включении», «Приоритет сообщения при включении» и т.п.'),
    scale: z.string().max(256).optional().describe('Шкала атрибута (HasScale): "DI" → «Шкала DI» из библиотек') }),
  z.strictObject({ op: z.literal('move'), id: ref, parent: ref }),
  z.strictObject({ op: z.literal('delete'), id: ref, expected: z.string().optional().describe('Ожидаемое имя') }),
  z.strictObject({ op: z.literal('bind'), id: ref.describe('Элемент окна (или сразу его параметр)'),
    param: z.string().max(512).optional().describe('Имя или подпись параметра элемента, например "Нажата"'),
    to: ref.describe('Тег, атрибут или параметр программы'),
    direction: z.enum(['both', 'read', 'write']).optional().describe('read: тег → элемент, write: элемент → тег, both (по умолчанию) — как перетаскивание в редакторе'),
    converter: sameConverter('Как converter в op converter: {map: {"True": "АВАРИЯ", "False": "НОРМА"}}').optional() }),
  z.strictObject({ op: z.literal('converter'), id: ref.describe('Привязка (View.Connection), элемент окна с param или атрибут объекта (связь ReadValue с каналом; объект + param — путь атрибута)'), param: z.string().max(512).optional(), converter })
    .describe('Задать или заменить конвертер входящей привязки окна или «Преобразование входящей связи» атрибута объекта (type none — убрать)'),
  z.strictObject({ op: z.literal('image'), id: ref.describe('Окно'), file: z.string().min(1).max(1024).describe('SVG (планы, фоны), PNG, JPG, BMP, GIF'),
    name: z.string().max(512).optional().describe('Имя ресурса в «Медиа» (по умолчанию имя файла); существующий ресурс с этим именем обновляется'),
    place: z.union([bool(), z.object({ x: z.number().optional(), y: z.number().optional(), w: z.number().optional(), h: z.number().optional(), name: z.string().max(512).optional() })]).optional()
      .describe('Разместить «Картинку» с этим ресурсом; по умолчанию x=y=0, размер картинки'),
    library: ref.optional().describe('Другой элемент библиотеки вместо «Примитивы.Картинка»'), props: props.optional(), upsert, preserve })
    .describe('Картинка в «Медиа» окна из файла, тип и размер определяются сами'),
  z.strictObject({ op: z.literal('clear'), id: ref.describe('Окно или панель'),
    parts: z.array(z.enum(['Схема', 'Связи'])).min(1).max(2).optional().describe('По умолчанию обе: все элементы схемы и все привязки'),
    match: z.string().max(512).optional().describe('Маска имени элементов схемы (* и ?), например "tl_*"; привязки, оставшиеся без конца, удаляются'),
    keep: z.array(z.string().max(512)).max(100).optional().describe('Маски имён, которые не удалять (нарисованное или сдвинутое вручную), например ["zone_*"]; их привязки остаются') })
    .describe('Очистить окно: удалить элементы «Схемы» и/или «Связи» одной операцией'),
  z.strictObject({ op: z.literal('action'), id: ref.describe('Элемент окна (кнопка и т.п.)'), event: z.string().max(128).optional().describe('Событие, по умолчанию Click'),
    kind: z.string().max(128).optional().describe('open — открыть окно (target=окно), impulse — импульс в переменную (target=атрибут, «Длительность» по умолчанию 1s), set — задать параметр (target → «Приемник», значение props {"Значение": v}), close — закрыть окно; или имя из ViewTypes (…Action) с param'),
    target: ref.optional(), param: z.string().max(256).optional().describe('Параметр действия для target, если kind не из списка'),
    props: props.optional().describe('Параметры действия по имени, например {"Длительность": "2s"}') })
    .describe('Действие по событию элемента, как в редакторе событий'),
  z.strictObject({ op: z.literal('style'), id: ref.describe('Окно или панель'),
    match: z.union([z.string().max(512), z.object({ name: z.string().max(512).optional(), type: z.string().max(256).optional(),
      of: z.string().max(1024).optional().describe('Подстрока пути окна библиотеки, экземпляр которого элемент') })]).optional()
      .describe('Маска имени ("tl_*") или {name, type, of}; без match — все элементы'),
    props, deep: bool().optional().describe('Включая элементы внутри панелей и групп (по умолчанию да)'),
    strict: bool().optional().describe('true — ошибка, если у элемента нет свойства; по умолчанию такие пропускаются (missing)') })
    .describe('Одни и те же свойства всем подходящим элементам окна'),
  z.strictObject({ op: z.literal('tab'), id: ref.describe('«Панель вкладок» (элемент окна)'), name: z.string().min(1).max(512),
    title: z.string().max(512).optional().describe('«Заголовок вкладки», по умолчанию name'), props: props.optional() })
    .describe('Новая вкладка панели вкладок; элементы в неё — place parent="$n" или "<id окна>/<панель>/<вкладка>"'),
  z.strictObject({ op: z.literal('pens'), id: ref.describe('Тренд (элемент окна)'),
    pens: z.array(z.object({ to: ref.describe('Атрибут/тег, который рисует перо'), name: z.string().max(512).optional(),
      color: z.string().max(64).optional().describe('Red, #FF0000'), min: z.number().optional(), max: z.number().optional(),
      label: z.string().max(512).optional().describe('Подпись Y'), unit: z.string().max(64).optional(), width: z.number().optional(),
      format: z.string().max(64).optional().describe('Формат значений Y, f3'), group: z.string().max(256).optional(),
      visible: bool().optional(), autoscale: bool().optional(), style: z.string().max(64).optional().describe('Стиль линии: Solid…'),
      kind: z.string().max(64).optional().describe('Тип графика: Line…'), props: props.optional().describe('Другие поля пера по подписи') })).min(1).max(100),
    replace: bool().optional().describe('Удалить существующие перья') })
    .describe('Перья тренда: элемент массива «Перья» на каждое, «Значение» привязано к to'),
  z.strictObject({ op: z.literal('filters'), id: ref.describe('Журнал (элемент окна)'),
    filters: z.array(z.object({ name: z.string().max(512).optional(), enabled: bool().optional(), canDisable: bool().optional().describe('Отключаемый'),
      combine: z.enum(['И', 'Или']).optional().describe('Тип объединения условий'),
      conditions: z.array(z.object({ field: z.string().max(256).describe('Поле сообщения: Активность, Приоритет, Квитировано, Сообщение, Объект…'),
        compare: z.enum(['==', '!=', '<', '<=', '>', '>=', 'Содержит', 'Не содержит']).optional().describe('По умолчанию =='),
        value: z.union([z.string().max(4096), z.number(), bool()]).optional(),
        type: z.enum(['Сравнение значений', 'Принадлежность типу', 'Отношение к узлу']).optional(), name: z.string().max(512).optional() })).max(50).optional() })).min(1).max(50),
    replace: bool().optional().describe('Удалить существующие фильтры журнала') })
    .describe('Фильтры журнала, как в «Редактировать журнал»'),
  z.strictObject({ op: z.literal('order'), id: ref.describe('Экземпляр (объект, узел)'), source: ref.describe('Его тип/элемент в библиотеке') })
    .describe('Порядок детей экземпляра (на всю глубину) как в библиотечном элементе — лечит «Порядок элементов … не совпадает» в editor_check; instance делает это сам'),
  z.strictObject({ op: z.literal('repair'), id: ref.optional().describe('По умолчанию весь проект') })
    .describe('Вернуть папкам «Программы» внутреннее имя, без которого компилятор их не видит и ST не исполняется (находит editor_check)'),
  z.strictObject({ op: z.literal('layer'), id: ref.optional(), ids: z.array(ref).min(1).max(1000).optional(),
    to: z.enum(['front', 'back']).optional(), above: ref.optional().describe('Сразу над этим элементом'), below: ref.optional().describe('Сразу под этим элементом') })
    .describe('Порядок слоёв на схеме окна: кто поверх кого (последний в дереве рисуется сверху); одно из to/above/below'),
  z.strictObject({ op: z.literal('link'), source: ref, target: ref, type: z.string().min(1).max(512),
    converter: sameConverter('Как в op converter; только для ReadValue: «Преобразование входящей связи» атрибута source (инверсия: {map:{"True":"False","False":"True"}})').optional() }),
  z.strictObject({ op: z.literal('unlink'), source: ref, target: ref, type: z.string().min(1).max(512) }),
]);
prepareEdit = a => prepareEditOps(a, op);
tool('editor_edit', 'Изменить проект одной транзакцией: одна запись Undo, при любой ошибке не применяется ничего. На диск — только editor_save.\n'
  + 'Ссылка на элемент (id, parent, source, to…): ' + REF_FORMS + '; "$n" — элемент, созданный операцией n этого пакета, "$n.Путь.Внутри" — его дочерний.\n'
  + 'props: имя — техническое (Designer.Layout.X), короткое (X) или подпись («Текст»); параметр окна с занятым именем (Icon, Value) — "param:Icon".\n'
  + 'Операции: set (ids — многим), rename, place (окно библиотеки → на схему), copy (times+step — ряд; links=false / remap — внешние связи копии), instance (экземпляр типа библиотеки), create (по типу), copyprops, relink (перенести связи с ветки from на ветку to), move, layer (кто поверх кого), delete (привязку — по её id), bind (параметр элемента ↔ тег), converter, link/unlink, st (код ST), image, clear, action (клик → окно, импульс, значение), style (по маске), tab, pens, filters, order, repair.\n'
  + 'rename и delete предупреждают (warnings), если имя осталось в коде ST или оборваны связи. Код из st сразу компилируется (и в dryRun): ошибки со строкой — в warnings. Пакеты, сгенерированные скриптом, — через opsFile; больше chunk операций — несколькими транзакциями, «$n» сквозные.\n'
  + 'Ответ: счётчики, created {ключ: id} (до 50; все — createdFile), details, warnings; verbose — полный; dryRun — проверить без применения. Перед первой записью за сессию делается ZIP-копия (backup=false — без неё).',
  { ...project, description: z.string().max(512).optional(), ops: z.array(op).min(1).max(MAX_OPS).optional(),
    opsFile: z.union([z.string().max(1024), z.array(z.string().max(1024)).min(1).max(100)]).optional()
      .describe('UTF-8 JSON-файл (или список файлов): массив операций или {"ops": [...]}; добавляются после ops по порядку, «$n» в каждом — от первой операции этого файла'),
    upsert: z.union([bool(), z.enum(['update', 'skip'])]).optional()
      .describe('Для всех place/image пакета: элемент с таким именем уже есть — обновить (update/true) или не трогать (skip); повторные bind/action к тому же тегу/окну не дублируются никогда'),
    preserve: z.array(z.string().max(512)).max(100).optional().describe('Для всех place/image пакета при upsert: свойства, которые не перезаписывать, например ["X","Y","Геометрия"]'),
    createdMode: z.enum(['replace', 'merge']).optional().describe('createdFile: replace (по умолчанию) или merge — дописать к ключам, уже лежащим в файле'),
    quiet: bool().optional().describe('Только счётчики: без created и details (ошибки приходят всегда)'),
    createdFile: z.string().max(1024).optional().describe('Записать полный {имя: id} созданных в этот JSON-файл, в ответе только путь и число'),
    chunk: z.number().int().min(50).max(5000).optional().describe('Размер части для больших пакетов (по умолчанию 1000)'),
    backup: bool().optional().describe('false — без ZIP-копии перед первой записью'),
    dryRun: bool().optional().describe('Выполнить, показать результаты и откатить'),
    verbose: bool().optional().describe('Полный результат каждой операции') },
  async ({ project: p, ...a }) => runEdit((args, opts) => editorCall('edit', args, { project: p, ...opts }), () => editorSession(p), await prepareEdit(a)),
  { readOnly: false, destructive: true });

tool('editor_export', 'Выгрузить поддерево в файл: TSV/JSON (id, путь, тип, props), JSONL (сырые свойства и связи с направлением — полный анализ без вывода в контекст) или весь ST в один .txt со склейкой одинаковых текстов. Ответ: путь и счётчики.',
  { ...project, root: ref, file: z.string().min(1).max(1024).describe('Путь к .tsv или .json'),
    props: z.array(z.string().max(512)).max(30).optional().describe('Колонки значений свойств (имя или подпись); WindowGeometry — контур «Полигона» в координатах окна'),
    depth: z.number().int().min(0).max(200).optional(), types: z.array(z.string().max(256)).max(50).optional().describe('Писать только элементы этих типов: View.ViewUsage, ViewUsage или полное имя (обход всё равно полный)'),
    skip: z.array(z.string().max(256)).max(50).optional().describe('Не заходить в дочерние с такими именами, например ["Ресурсы","Настройки"]'),
    stop: z.array(z.string().max(256)).max(50).optional().describe('Типы (имя или подпись), внутрь которых не спускаться, например ["Экземпляр объекта","Канал"]'),
    relative: bool().optional().describe('Пути относительно root'),
    mode: z.enum(['rows', 'jsonl', 'st']).optional().describe('rows — TSV/JSON по расширению; jsonl (и по расширению .jsonl) — строка на элемент: id, path, type, p (сохранённые свойства), l («Тип|Forward|id|путь»), для анализа больших проектов; st — весь код ST поддерева в один текстовый файл с заголовком пути перед каждым блоком'),
    links: bool().optional().describe('jsonl: false — без связей'),
    dedupe: bool().optional().describe('st: одинаковые тексты один раз со списком всех путей (по умолчанию да)'),
    overwrite: bool().optional().describe('true — заменить существующий файл') },
  async ({ overwrite, ...a }) => { await mayWrite(a.file, overwrite); return call('export', { timeoutMs: 600000 })(a); }, { readOnly: false });

tool('editor_preview', 'PNG-схема раскладки окна в файл (прямоугольники элементов с именами и заливкой, панели вложенно) — проверить расположение без скриншотов редактора. В ответе путь, размер, число наложений соседних элементов и элементы за границей окна. Это не отрисовка исполнительной системы.',
  { ...project, id: ref.describe('Окно или панель'), file: z.string().max(1024).optional().describe('По умолчанию %LOCALAPPDATA%\\MasterSCADA-MCP\\previews'),
    scale: z.number().min(0.1).max(4).optional(), labels: bool().optional(), depth: z.number().int().min(0).max(10).optional().describe('Глубина вложенных панелей (по умолчанию 3)'),
    overwrite: bool().optional().describe('true — заменить существующий файл') },
  async ({ overwrite, ...a }) => { if (a.file) await mayWrite(a.file, overwrite); return call('preview')(a); }, { readOnly: false });

tool('editor_text', 'Найти/заменить текст во всех строковых свойствах проекта (подписи элементов окон, имена, описания, начальные значения, код ST). Сначала без apply: count, byProperty, previewHash и rows (по умолчанию 30) с фрагментом вокруг первого совпадения (old/new) и числом совпадений n; при root пути относительно root. Чтобы только сверить число замен, ставьте limit=1. Для записи — тот же запрос с apply=true и previewHash. properties — ограничить точными именами свойств (например Designer.Font.Text), root — веткой.',
  { ...project, find: z.string().min(1).max(4096), replace: z.string().max(4096).optional().describe('Без replace — только поиск'), exact: bool().optional(), ignoreCase: bool().optional(),
    properties: z.array(z.string().max(512)).max(100).optional(), root: ref.optional(), apply: bool().optional(),
    previewHash: z.string().regex(/^[a-f0-9]{64}$/).optional(), ...page,
    backup: bool().optional().describe('false — без ZIP-копии перед первой записью') },
  ({ project: p, ...a }) => {
    if (a.apply && a.replace === undefined) throw Error('apply без replace: укажите строку замены (пустая строка удаляет найденное).');
    return editorCall('text', a, { project: p });
  }, { readOnly: false, destructive: true });

tool('editor_undo', 'Отменить (или redo=true — повторить) последние действия в истории редактора, включая сделанные человеком.',
  { ...project, steps: z.number().int().min(1).max(100).optional(), redo: bool().optional() },
  ({ project: p, redo, ...a }) => editorCall(redo ? 'redo' : 'undo', a, { project: p }), { readOnly: false });

tool('editor_save', 'Сохранить проект на диск.', project, call('save'), { readOnly: false });
tool('editor_audit', 'Аудит проекта только чтением: выгрузка Объекты/Система/Библиотеки в JSONL и проверки — протокол TGW_<октет>_<порт> ↔ IP/порт модулей, имя модуля ↔ объект его каналов, дубли модулей, модуль без «Отказ», каналы без связей, тип канала и «Тип данных в устройстве» ≠ типу атрибута (BIT → BOOL), масштабирование с нулевыми границами, ФБ без ссылок / в двух библиотеках, «Отключить исполнение», сообщения (пустые, повторы, приоритеты вне списка), CONV не OnStartup, «Открыть окно» без цели, окна без входа/выхода. Полный отчёт — в файл, в ответе счётчики и первые limit строк каждой проверки; stats — статистика окон (размеры, заливки, кегли, действия) и проекта.',
  { ...project,
    checks: z.array(z.enum(Object.keys(CHECKS))).max(30).optional().describe('Какие проверки (по умолчанию все)'),
    priorities: z.array(z.number().int()).max(50).optional().describe('Допустимые приоритеты сообщений, например [290, 490, 500]; без списка приоритеты не проверяются'),
    standardLibs: z.array(z.string().max(256)).max(50).optional().describe('Библиотеки, чьи ФБ не проверять (по умолчанию стандартные: Стандартная, BaseObjects, OSCAT, Protocols, HMI…)'),
    roots: z.array(z.string().max(1024)).max(10).optional().describe('Что выгружать (по умолчанию ["Объекты","Система","Библиотеки"])'),
    dump: z.array(z.string().max(1024)).max(20).optional().describe('Готовые JSONL-выгрузки (editor_export mode=jsonl) вместо новой выгрузки; редактор не нужен'),
    file: z.string().max(1024).optional().describe('Отчёт (по умолчанию %LOCALAPPDATA%\\MasterSCADA-MCP\\audit\\<проект>.txt)'),
    limit: z.number().int().min(0).max(200).optional().describe('Строк каждой проверки в ответе (по умолчанию 5)'),
    stats: bool().optional().describe('Добавить статистику окон и проекта'), overwrite: bool().optional().describe('true — заменить существующий файл') },
  async ({ project: p, checks, priorities, standardLibs, roots, dump, file, limit = 5, stats, overwrite }) => {
    if (file) await mayWrite(file, overwrite);
    const dir = path.join(process.env.LOCALAPPDATA ?? os.tmpdir(), 'MasterSCADA-MCP', 'audit');
    await mkdir(dir, { recursive: true });
    let files = dump, name = 'dump', exported;
    if (!files?.length) {
      const st = await editorCall('status', {}, { project: p });
      name = String(st.project ?? 'project').replace(/[\\/:*?"<>|]/g, '_');
      files = []; exported = {};
      for (const root of roots ?? ['Объекты', 'Система', 'Библиотеки']) {
        const f = path.join(dir, `${name}.${root.replace(/[\\/:*?"<>|]/g, '_')}.jsonl`);
        const r = await editorCall('export', { root, file: f, mode: 'jsonl' }, { project: p, timeoutMs: 600000 });
        files.push(f); exported[root] = r.rows;
      }
    }
    const items = await readDump(files);
    const result = runAudit(items, { checks, limit, priorities, standardLibs });
    const report = file ?? path.join(dir, `${name}.txt`);
    await writeFile(report, result.report, 'utf8');
    const out = { report: path.resolve(report), items: result.items, exported, dumps: files, summary: result.summary, samples: result.samples };
    if (stats) { const ctx = auditIndex(items); out.stats = { project: projectStats(ctx), windows: windowStats(ctx) }; }
    return out;
  }, { readOnly: false });

tool('editor_backup', 'ZIP-копия проекта (в %LOCALAPPDATA%\\MasterSCADA-MCP\\backups). Редактор открыт — его экспортом; закрыт — архив папки проекта без Cache (project — имя проекта из Projects или путь к папке; базы .fdb не должны быть заняты).',
  { ...project, file: z.string().max(1024).optional().describe('Путь к zip (только при закрытом редакторе)'), offline: bool().optional().describe('true — сразу архив папки, не обращаясь к редактору (проект должен быть закрыт)') },
  async ({ project: p, file, offline }) => {
    if (!offline) {
      try { return await editorCall('backup', {}, { project: p, timeoutMs: 600000 }); }
      catch (e) { if (!['EDITOR_NOT_RUNNING', 'PROJECT_NOT_OPEN', 'NO_PROJECT'].includes(e.code)) throw e; if (!p) throw Error(e.message + ' Для архива без редактора укажите project — имя проекта или путь к папке.'); }
    }
    return (await import('./backup.mjs')).folderBackup(p, file);
  }, { readOnly: false });
const perKind = z.number().int().min(1).max(5000).optional().describe('Примеров каждого вида ошибки (по умолчанию 5)');
tool('editor_check', 'Быстрая проверка (секунды): CheckProject редактора, весь код ST компилятором редактора (программа, строка, сообщение), связи ReadValue/WriteValue, выходящие из типа библиотеки. root — только код ST внутри элемента. Однотипные ошибки сгруппированы.',
  { ...project, root: ref.optional(), st: bool().optional().describe('false — без компиляции ST'), limit: perKind }, call('check', { timeoutMs: 600000 }));
tool('editor_compile', '«Компилировать и проверить» редактора без окна: полная компиляция открытого проекта, включая несохранённые правки (десятки секунд). В работающую среду исполнения ничего не загружает. ok=true — ошибок нет.',
  { ...project, limit: perKind }, async ({ project: p, limit }) => {
    let state = await editorCall('compile', { start: true, limit }, { project: p, timeoutMs: 120000 });
    for (const until = Date.now() + 1200000; state.running && Date.now() < until;) {
      await new Promise(done => setTimeout(done, 500));
      state = await editorCall('compile', { limit }, { project: p, timeoutMs: 120000 });
    }
    return state;
  }, { readOnly: false });
tool('editor_open', 'Показать элемент в дереве редактора (чтобы пользователь увидел, о чём речь).', { ...project, id: ref }, call('open'));
tool('editor_types', 'Типы элементов, свойств или связей установленной версии MasterSCADA.',
  { ...project, kind: z.enum(['item', 'property', 'link']).optional(), query: z.string().max(256).optional(), ...page }, call('types'));
tool('editor_script', 'C# с полным доступом к API в процессе редактора — для того, чего нет в других инструментах. code — тело метода object Run(ProjectInstance Project), обязательно return; результат сериализуется в JSON — возвращайте компактно (строки "id путь", счётчики), без полных дампов свойств. Готовые хелперы (не ищите API рефлексией): Item(id) / Item("путь") → ItemInstance; it.DisplayName, it.FullName, it.Id, it.Kids() (дочерние), it.Get("Тех.Имя"), it.Set("Тех.Имя", v), it.Kid("имя"), it.At("ВУ.Пуск"), it.All() (все потомки), it.Props("фильтр") (панель свойств строками), it.SetProp("Подпись", v); ReadText(файл) — UTF-8 с \\r\\n. Переменные объявляйте как ItemInstance, не dynamic: на dynamic методы-расширения (Kids и др.) не вызываются. Код ST пишите операцией editor_edit op=st, не скриптом; свойство MasterSCADA.Program.AlgoritmST не записывайте (служебное, транзакцией не откатывается). Выполняется в транзакции (отменяется editor_undo). Полное доверие: побочные эффекты вне модели проекта не откатываются. Не для команд оборудованию.',
  { ...project, code: z.string().min(1).max(262144), checkOnly: bool().optional().describe('true — только компиляция'),
    backup: bool().optional().describe('false — без ZIP-копии перед первой записью'),
    readOnly: bool().optional().describe('true — для чтения/анализа: без резервной копии, любые изменения автоматически откатываются') },
  call('script'), { readOnly: false, destructive: true });

// ---------- offline tools (no editor needed) ----------
const query = z.string().max(256).optional(), file = z.string().min(1).max(164);
tool('project_list', 'Локальные сборки узлов MasterSCADA 4D из ProjectsServiceData.', {}, async () => (await import('./project.mjs')).builds());
tool('project_elements', 'Дерево элементов из снимка сборки (без редактора). ID проекта не равен OPC UA NodeId.',
  { build: z.string(), query, ...page }, async a => (await import('./project.mjs')).elements(a));
tool('project_tables', 'CSV в папке обмена.', {}, async () => (await import('./tables.mjs')).listTables());
tool('project_table_read', 'Колонки, хеш и строки CSV. row — индекс записи после заголовка, начиная с 1.',
  { file, query, ...page }, async a => (await import('./tables.mjs')).inspectTable(a));
tool('project_table_patch', 'Создать новую CSV-копию с изменёнными ячейками для ручного импорта.', {
  file, output: file, sha256: z.string().regex(/^[0-9a-f]{64}$/),
  edits: z.array(z.object({ row: z.number().int().positive(), column: z.number().int().nonnegative(),
    expected: z.string().max(32768), value: z.string().max(32768) })).min(1).max(500)
}, async a => (await import('./tables.mjs')).patchTable(a), { readOnly: false });
const nodeId = z.string().min(1).max(1024);
tool('opc_browse', 'Дочерние узлы OPC UA работающего узла. По умолчанию Objects (i=85).',
  { nodeId: nodeId.optional(), ...page }, async a => (await import('./opc.mjs')).browse(a));
tool('opc_read', 'Прочитать до 100 тегов работающего узла по OPC UA.', { nodeIds: z.array(nodeId).min(1).max(100) },
  async a => (await import('./opc.mjs')).readTags(a));

// Without $schema a client reads them as JSON Schema 2020-12: no z.tuple (its draft-07 form is invalid there and the tool is dropped).
// The schemas are in the context of every session. Size limits are still enforced here, but a model does not need to read them.
const NOISE = new Set(['maxLength', 'minLength', 'maxItems', 'minItems', 'exclusiveMinimum', '$schema', 'propertyNames']);
const slim = (v, names) => Array.isArray(v) ? v.map(x => slim(x))
  : v && typeof v === 'object' ? Object.fromEntries(Object.entries(v)
    .filter(([k, x]) => names || !(NOISE.has(k) || (k === 'maximum' || k === 'minimum') && Math.abs(x) > 1e15))
    .map(([k, x]) => [k, slim(x, k === 'properties')])) : v;
const listTools = server.server._requestHandlers.get('tools/list');
server.server.setRequestHandler(ListToolsRequestSchema, async (request, extra) => {
  const list = await listTools(request, extra);
  return { ...list, tools: list.tools.map(t => ({ ...t, inputSchema: slim(t.inputSchema) })) };
});

await server.connect(new StdioServerTransport());
