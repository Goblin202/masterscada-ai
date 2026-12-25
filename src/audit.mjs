// Project audit over JSONL dumps (editor_export mode jsonl): {id, path, type, p: stored properties, l: ["Тип|Forward|id|путь"]}.
// Every check returns violations as short lines; nothing here talks to the editor, so the checks run on any dump.
import { createReadStream } from 'node:fs';
import { createInterface } from 'node:readline';

const MS = 'MasterSCADA.';
const T = {
  object: MS + 'Object', instance: MS + 'ObjectInstance', protocol: MS + 'System.Protocol', module: MS + 'System.IOModule', channel: MS + 'System.Channel',
  attribute: MS + 'Attribute', window: MS + 'View.ViewDeclarationInObject', connection: MS + 'View.Connection',
  openWindow: MS + 'View.Action.OpenWindow', openDialog: MS + 'View.Action.OpenDialog',
};
// Libraries shipped with MasterSCADA: their FBs are not the project's to audit.
export const STANDARD_LIBS = ['Стандартная', 'BaseObjects', 'OSCAT', 'Protocols', 'HMI', 'Типы данных', 'WirenBoard', 'HVaC'];

export async function readDump(files) {
  const items = [];
  for (const file of [].concat(files)) {
    const rl = createInterface({ input: createReadStream(file, 'utf8'), crlfDelay: Infinity });
    for await (const line of rl) if (line.trim()) items.push(JSON.parse(line));
  }
  return items;
}

export function index(items) {
  const byId = new Map(), byPath = new Map(), kids = new Map(), pos = new Map();
  items.forEach((o, i) => pos.set(o, i));
  for (const o of items) {
    byId.set(o.id, o); byPath.set(o.path, o);
    const parent = o.path.slice(0, o.path.lastIndexOf('.'));
    if (!kids.has(parent)) kids.set(parent, []);
    kids.get(parent).push(o);
  }
  const links = o => (o.l ?? []).map(s => { const [type, dir, id, ...rest] = s.split('|'); return { type, forward: dir === 'Forward', id: +id, path: rest.join('|') }; });
  const name = o => o.path.slice(o.path.lastIndexOf('.') + 1);
  const under = (o, prefix) => o.path.startsWith(prefix + '.');
  const sub = o => items.filter(x => under(x, o.path)); // used only for small subtrees
  const iv = path => byPath.get(path)?.p?.['MasterSCADA.Var.InitialValue'];
  return { items, byId, byPath, pos, kids: p => kids.get(p) ?? [], links, name, under, sub, iv };
}

const VALUE_LINKS = new Set([MS + 'ReadValue', MS + 'WriteValue']);
const isRef = t => t === 'Reference' || t === MS + 'Reference';
// Templates in libraries are not the project's devices: module/channel checks look at Система and Объекты only.
const inProject = o => !o.path.startsWith('Библиотеки.');
const plain = t => String(t ?? '').replace(/^SYSTEM_|_PARAM$/g, '');
// Data type of a variable: the stored MasterSCADA.Var.Type, else the HasType link (most channel ends keep only the link).
const varType = (ctx, o) => {
  if (!o) return '';
  const t = o.p?.['MasterSCADA.Var.Type'] ?? ctx.links(o).find(l => l.type === MS + 'HasType' && l.forward)?.path.split('.').pop();
  return plain(t);
};

// Descendants of a node by path prefix, from a pre-sorted list (items are dumped depth-first, so a subtree is contiguous).
function subtreeOf(ctx, o) {
  const out = [];
  const start = ctx.pos.get(o) ?? -1;
  for (let i = start + 1; i < ctx.items.length && ctx.items[i].path.startsWith(o.path + '.'); i++) out.push(ctx.items[i]);
  // Dumps are depth-first, so a subtree follows its root; otherwise fall back to a scan.
  return out.length || ctx.kids(o.path).length === 0 ? out : ctx.items.filter(x => ctx.under(x, o.path));
}

function valueLinks(ctx, o) { return ctx.links(o).filter(l => VALUE_LINKS.has(l.type)); }

// Object an attribute belongs to: the nearest ancestor of type Object.
function objectOf(ctx, path) {
  for (let p = path; p.includes('.'); p = p.slice(0, p.lastIndexOf('.'))) {
    const o = ctx.byPath.get(p);
    if (o && (o.type === T.object || o.type === T.instance)) return o;
  }
  return null;
}

// Names of one device in different naming schemes: equal, one ends with the other (SHDS1 / FUCK_SHDS1), or the same
// last token, «_» or space (SHO_RO1 / LIGHT_RO1, SHUDN_010 / DN_POM_010, SM_ВРУ1_АВР1 / Счётчик АВР1). V13 / V28 differ.
function sameDevice(a, b) {
  a = a.toUpperCase(); b = b.toUpperCase();
  if (a === b || a.endsWith('_' + b) || b.endsWith('_' + a)) return true;
  const tail = s => s.split(/[_\s]+/).pop();
  return /[_\s]/.test(a) && /[_\s]/.test(b) && tail(a) === tail(b);
}

// ST without comments and string literals, for keyword searches.
const stripSt = t => t.replace(/\(\*[\s\S]*?\*\)/g, ' ').replace(/\/\/[^\n]*/g, ' ').replace(/"[^"]*"|'[^']*'/g, '""');

export const CHECKS = {
  protocolAddress: {
    title: 'Имя протокола TGW_<октет>_<порт>_… не совпадает с IP/портом модулей',
    run(ctx) {
      const out = [];
      for (const pr of ctx.items.filter(o => o.type === T.protocol && inProject(o))) {
        const m = /^TGW_(\d+)_(\d+)/i.exec(ctx.name(pr));
        if (!m) continue;
        for (const mod of ctx.kids(pr.path).filter(o => o.type === T.module)) {
          const ip = ctx.iv(`${mod.path}.Настройки.Настройки связи.IP адрес`), port = ctx.iv(`${mod.path}.Настройки.Настройки связи.IP port`);
          const octet = ip ? String(ip).split('.').pop() : null;
          if ((octet != null && octet !== m[1]) || (port != null && String(port) !== m[2]))
            out.push(`${ctx.name(pr)}.${ctx.name(mod)}: IP ${ip ?? '—'}, порт ${port ?? '—'}`);
        }
      }
      return out;
    },
  },
  moduleObject: {
    title: 'Имя модуля не совпадает с объектом, с которым связаны его каналы',
    run(ctx) {
      const out = [];
      for (const mod of ctx.items.filter(o => o.type === T.module && inProject(o))) {
        const objects = new Map();
        for (const x of subtreeOf(ctx, mod)) for (const l of valueLinks(ctx, x)) {
          if (!l.path.startsWith('Объекты.')) continue;
          const obj = objectOf(ctx, l.path);
          if (obj) objects.set(obj.path, (objects.get(obj.path) ?? 0) + 1);
        }
        if (objects.size !== 1) continue; // a module feeding several objects has no single name to match
        const [objPath] = objects.keys();
        const objName = objPath.slice(objPath.lastIndexOf('.') + 1);
        if (!sameDevice(ctx.name(mod), objName)) out.push(`${mod.path.split('.').slice(-2).join('.')} → ${objPath}`);
      }
      return out;
    },
  },
  moduleDuplicates: {
    title: 'Одинаковые имена модулей в разных протоколах',
    run(ctx) {
      const by = new Map();
      for (const mod of ctx.items.filter(o => o.type === T.module && inProject(o))) {
        const n = ctx.name(mod).toUpperCase();
        if (!by.has(n)) by.set(n, []);
        by.get(n).push(mod.path.split('.').slice(-2, -1)[0]);
      }
      return [...by].filter(([, ps]) => ps.length > 1).map(([n, ps]) => `${n}: ${ps.join(', ')}`);
    },
  },
  moduleFault: {
    title: 'Модуль без связи «Отказ»',
    run: ctx => ctx.items.filter(o => o.type === T.module && inProject(o)).filter(mod => {
      const fault = ctx.byPath.get(mod.path + '.Отказ');
      return !fault || valueLinks(ctx, fault).length === 0;
    }).map(mod => mod.path.split('.').slice(-2).join('.')),
  },
  channelUnlinked: {
    title: 'Канал без единой связи',
    run: ctx => ctx.items.filter(o => o.type === T.channel && inProject(o))
      .filter(ch => valueLinks(ctx, ch).length === 0 && subtreeOf(ctx, ch).every(x => valueLinks(ctx, x).length === 0))
      .map(ch => ch.path.split('.').slice(-3).join('.')),
  },
  channelType: {
    title: 'Тип данных канала не равен типу связанного атрибута',
    run(ctx) {
      const out = [];
      for (const ch of ctx.items.filter(o => o.type === T.channel && inProject(o))) {
        for (const side of ['Вход', 'Выход']) {
          const end = ctx.byPath.get(`${ch.path}.${side}`);
          const type = varType(ctx, end);
          if (!end || !type) continue;
          for (const l of [...valueLinks(ctx, end), ...valueLinks(ctx, ch)]) {
            const attr = ctx.byId.get(l.id);
            const at = varType(ctx, attr);
            if (attr && at && at !== type) out.push(`${ch.path.split('.').slice(-3).join('.')} ${type} ↔ ${attr.path} ${at}`);
          }
        }
      }
      return [...new Set(out)];
    },
  },
  deviceType: {
    title: '«Тип данных в устройстве» канала не равен типу связанного атрибута (компилятор: неявное преобразование, например BIT → BOOL)',
    run(ctx) {
      const out = [];
      for (const ch of ctx.items.filter(o => o.type === T.channel && inProject(o))) {
        const dev = String(ctx.iv(`${ch.path}.Настройки.Тип данных в устройстве`) ?? '').trim().toUpperCase();
        if (!dev) continue;
        const ends = ['Вход', 'Выход'].map(s => ctx.byPath.get(`${ch.path}.${s}`)).filter(Boolean);
        for (const l of [ch, ...ends].flatMap(e => valueLinks(ctx, e))) {
          const attr = ctx.byId.get(l.id);
          const at = varType(ctx, attr);
          if (attr && at && at !== dev) out.push(`${ch.path.split('.').slice(-3).join('.')} ${dev} → ${attr.path} ${at}`);
        }
      }
      return [...new Set(out)];
    },
  },
  scaling: {
    title: '«Включить масштабирование» при нулевых или равных границах',
    run: ctx => ctx.items.filter(o => o.type === T.channel && inProject(o) && o.p['MasterSCADA.Channel.UseScaling'] === true).filter(ch => {
      const v = k => Number(ch.p['MasterSCADA.Channel.' + k] ?? 0);
      return v('SourceMin') === v('SourceMax') || v('TargetMin') === v('TargetMax');
    }).map(ch => ch.path.split('.').slice(-3).join('.')),
  },
  fbRefs: {
    title: 'ФБ библиотеки без ссылок; один ФБ в двух библиотеках',
    run(ctx, opts) {
      const skip = new Set(opts.standardLibs ?? STANDARD_LIBS);
      const fbs = ctx.items.filter(o => /^MasterSCADA\.Program\.FunctionBlock(ST|FBD|LD|SFC|CS)?$/.test(o.type) && o.path.startsWith('Библиотеки.')
        && !skip.has(o.path.split('.')[1]));
      const out = [];
      const byName = new Map();
      for (const fb of fbs) {
        const refs = ctx.links(fb).filter(l => isRef(l.type) && !l.forward).length;
        if (refs === 0) out.push(`без ссылок: ${fb.path}`);
        const n = ctx.name(fb).toUpperCase();
        if (!byName.has(n)) byName.set(n, new Set());
        byName.get(n).add(fb.path.split('.')[1]);
      }
      for (const [n, libs] of byName) if (libs.size > 1) out.push(`в нескольких библиотеках: ${n} (${[...libs].join(', ')})`);
      return out;
    },
  },
  disabled: {
    title: 'Объекты, протоколы и модули с «Отключить исполнение»',
    run: ctx => ctx.items.filter(o => o.p['MasterSCADA.Program.DisableExecution'] === true && inProject(o) && [T.object, T.instance, T.protocol, T.module].includes(o.type))
      .map(o => o.path),
  },
  messages: {
    title: 'Сообщения (шкалы атрибутов и узлы «Сообщения»): пустые и повторяющиеся тексты, приоритеты вне списка, узел без условия',
    run(ctx, opts) {
      const out = [], texts = new Map();
      const allowed = opts.priorities?.length ? new Set(opts.priorities.map(Number)) : null;
      for (const a of ctx.items.filter(o => o.type === T.attribute && o.path.startsWith('Объекты.'))) {
        for (const [text, prio, label] of [['EventOn', 'EventOnPriority', 'вкл'], ['EventOff', 'EventOffPriority', 'выкл']]) {
          const when = label === 'вкл' ? 'включении' : 'выключении';
          const textVar = `${a.path}.Настройки шкалы.Сообщение при ${when}`, prioVar = `${a.path}.Настройки шкалы.Приоритет сообщения при ${when}`;
          const t = String(a.p[text] ?? ctx.iv(textVar) ?? '').trim();
          const pr = Number(a.p[prio] ?? ctx.iv(prioVar) ?? 0);
          // A text or priority brought by a link (e.g. from a CONV output) is set at run time: not empty, not comparable.
          const textLinked = linkedVar(ctx, textVar), prioLinked = linkedVar(ctx, prioVar);
          if (pr > 0 && !t && !textLinked) out.push(`пустой текст (${label}, приоритет ${pr}): ${a.path}`);
          if (pr > 0 && !prioLinked && allowed && !allowed.has(pr)) out.push(`приоритет ${pr} не из списка (${label}): ${a.path}`);
          if (t && !textLinked && pr > 0) { if (!texts.has(t)) texts.set(t, []); texts.get(t).push(a.path); }
        }
      }
      // Messages as «Сообщения» nodes (AlarmUsage): text in «Message», priority in «Severity», condition linked to «Active».
      // Objects and user libraries; only stored children are seen (an instance of a type inherits them unseen).
      const std = new Set((opts.standardLibs ?? STANDARD_LIBS).map(s => s.toLowerCase()));
      for (const u of ctx.items.filter(o => o.type === MS + 'AlarmUsage')) {
        const lib = u.path.startsWith('Библиотеки.') ? u.path.split('.')[1] : null;
        if (lib && std.has(lib.toLowerCase())) continue;
        const kid = ref => ctx.kids(u.path).find(k => k.p.RefName === ref || k.p.DisplayName === ref);
        const msg = kid('Message'), sev = kid('Severity'), act = kid('Active');
        const linked = k => k && ctx.links(k).some(l => l.type === MS + 'ReadValue');
        const t = String(msg?.p['MasterSCADA.Var.InitialValue'] ?? '').trim();
        const pr = Number(sev?.p['MasterSCADA.Var.InitialValue'] ?? NaN);
        if (msg && !t && !linked(msg)) out.push(`пустой текст: ${u.path}`);
        if (act && !linked(act)) out.push(`нет условия (Active не связан): ${u.path}`);
        if (allowed && Number.isFinite(pr) && !linked(sev) && !allowed.has(pr)) out.push(`приоритет ${pr} не из списка: ${u.path}`);
        if (t && !lib) { const k = `${t}`; if (!texts.has(k)) texts.set(k, []); texts.get(k).push(u.path); }
      }
      for (const [t, ps] of texts) if (ps.length > 1) out.push(`повтор «${t}» ×${ps.length}: ${ps.slice(0, 3).join('; ')}${ps.length > 3 ? '; …' : ''}`);
      return out;
    },
  },
  conv: {
    title: 'Строковые программы CONV (сборка текстов сообщений), выполняемые не «при старте» (OnStartup)',
    // Definitions only (ProgramST in types and objects); instances (ProgramInObjectInstance) inherit the setting.
    // A status CONV (object *_STTS, or CASE over the status word in its code) must run cyclically: not a defect.
    run: ctx => ctx.items.filter(o => o.type === MS + 'Program.ProgramST' && ctx.name(o).toUpperCase() === 'CONV'
      && o.p['MasterSCADA.Program.FBExecuteType'] !== 'OnStartup')
      .filter(o => {
        const owner = o.path.split('.Ресурсы.')[0];
        if (/_STTS$/i.test(owner)) return false;
        const code = ctx.kids(o.path).filter(k => k.type === MS + 'Program.POUAlgoritm.ST').map(k => String(k.p['Designer.Font.Text'] ?? '')).join('\n');
        return !/\bCASE\b/i.test(stripSt(code));
      })
      .map(o => `${o.path} (${o.p['MasterSCADA.Program.FBExecuteType'] ?? 'по умолчанию'})`),
  },
  openWindowTarget: {
    title: 'Действия «Открыть окно» без цели',
    run: ctx => ctx.items.filter(o => (o.type === T.openWindow || o.type === T.openDialog) && !o.path.startsWith('Библиотеки.'))
      .filter(o => targetOf(ctx, o) == null).map(o => o.path),
  },
  navigation: {
    title: 'Окна, в которые нет переходов, и окна без своих кнопок перехода/закрытия (меню шаблона экрана не учитывается; окна, вставленные в другое окно, не проверяются)',
    run(ctx) {
      const windows = ctx.items.filter(o => o.type === T.window && o.path.startsWith('Объекты.'));
      const incoming = new Set(), outgoing = new Set(), embedded = new Set();
      // Ways in besides «Открыть окно»: the start window (Reference from the screen template in Система). A window placed
      // inside another one (an element of its «Схема» referencing it: card, banner, nested AL/STTS) is part of its host
      // and needs neither a way in nor a way out.
      for (const o of ctx.items) for (const l of ctx.links(o)) {
        if (!isRef(l.type) || !l.forward) continue;
        if (o.path.startsWith('Система.')) incoming.add(l.path);
        else if (o.path.includes('.Схема.')) embedded.add(l.path);
      }
      const windowOf = path => { const i = path.indexOf('.Схема.'); return i < 0 ? null : path.slice(0, i); };
      for (const o of ctx.items) {
        if (!o.type.startsWith(MS + 'View.Action.')) continue;
        const from = windowOf(o.path);
        if (o.type === T.openWindow || o.type === T.openDialog) {
          const t = targetOf(ctx, o);
          if (t) { incoming.add(t); if (from) outgoing.add(from); } // an «Открыть окно» without a target leads nowhere
        } else if (from && /Backward|CloseWindow/.test(o.type)) outgoing.add(from);
      }
      const out = new Set();
      for (const w of windows) {
        if (embedded.has(w.path) && !incoming.has(w.path)) continue;
        if (!incoming.has(w.path)) out.add(`нет входа: ${w.path}`);
        if (!outgoing.has(w.path)) out.add(`нет выхода: ${w.path}`);
      }
      return [...out];
    },
  },
};

// A variable whose value comes over a ReadValue link.
function linkedVar(ctx, path) {
  const v = ctx.byPath.get(path);
  return !!v && ctx.links(v).some(l => l.type === MS + 'ReadValue');
}

// Window an «Открыть окно» action opens: its «Окно» parameter ← connection ← window (Scheme.InLink).
function targetOf(ctx, action) {
  const param = ctx.byPath.get(action.path + '.Окно');
  if (!param) return null;
  for (const l of ctx.links(param)) {
    if (l.type !== 'Scheme.OutLink') continue;
    const conn = ctx.byId.get(l.id);
    const from = conn && ctx.links(conn).find(x => x.type === 'Scheme.InLink');
    if (from) return from.path;
  }
  return null;
}

// Statistics (not violations): windows, palette, fonts, actions.
export function windowStats(ctx) {
  const windows = ctx.items.filter(o => o.type === T.window && o.path.startsWith('Объекты.'));
  const sizes = new Map(), fills = new Map(), fonts = new Map(), actions = new Map();
  const bump = (m, k) => k != null && k !== '' && m.set(k, (m.get(k) ?? 0) + 1);
  for (const w of windows) bump(sizes, `${w.p['Designer.Layout.Width'] ?? '?'}×${w.p['Designer.Layout.Height'] ?? '?'}`);
  for (const o of ctx.items) {
    if (!o.path.startsWith('Объекты.')) continue;
    if (o.type === MS + 'View.ViewUsage' || o.type === MS + 'View.ViewPanelUsage') {
      bump(fills, o.p['Designer.Element.Fill']); bump(fonts, o.p['Designer.Font.Size']);
    }
    if (o.type.startsWith(MS + 'View.Action.')) bump(actions, o.type.slice((MS + 'View.Action.').length));
  }
  const top = (m, n = 15) => Object.fromEntries([...m].sort((a, b) => b[1] - a[1]).slice(0, n));
  return { windows: windows.length, sizes: top(sizes), fills: top(fills, 20), fontSizes: top(fonts), actions: top(actions) };
}

export function projectStats(ctx) {
  const count = t => ctx.items.filter(o => o.type === MS + t && inProject(o)).length;
  return {
    objects: count('Object') + count('ObjectInstance'), protocols: count('System.Protocol'), modules: count('System.IOModule'),
    channels: count('System.Channel'), windows: count('View.ViewDeclarationInObject'), programs: count('Program.ProgramST'),
    stAlgorithms: count('Program.POUAlgoritm.ST'), archives: count('System.ArchiveRef') + count('System.EventsArchiveRef'),
    screens: count('View.Screen'), permissionGroups: count('Security.PermissionGroupType'),
  };
}

export function runAudit(items, { checks, limit = 5, ...opts } = {}) {
  const ctx = index(items);
  const names = checks?.length ? checks : Object.keys(CHECKS);
  const results = {};
  for (const n of names) {
    const c = CHECKS[n];
    if (!c) throw Error(`Нет проверки ${n}. Есть: ${Object.keys(CHECKS).join(', ')}`);
    results[n] = { title: c.title, lines: c.run(ctx, opts) };
  }
  const report = [];
  for (const [n, r] of Object.entries(results)) {
    report.push(`## ${n} — ${r.title}: ${r.lines.length}`);
    for (const line of r.lines) report.push('  ' + line);
    report.push('');
  }
  const summary = Object.fromEntries(Object.entries(results).map(([n, r]) => [n, r.lines.length]));
  const samples = Object.fromEntries(Object.entries(results).filter(([, r]) => r.lines.length).map(([n, r]) => [n, r.lines.slice(0, limit)]));
  return { summary, samples, report: report.join('\n'), items: items.length };
}
