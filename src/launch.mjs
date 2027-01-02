// editor_project: list, open and close projects. MasterSCADA itself opens a project in a new window by starting
// `ms4d /o "<project folder>"`, so opening needs neither the mouse nor an editor that is already running.
import { execFile, spawn } from 'node:child_process';
import path from 'node:path';
import { access, readdir, stat } from 'node:fs/promises';
import { editorCall, listSessions } from './editor.mjs';

const EXE = () => path.join(process.env.MASTERSCADA_BIN || 'C:\\Program Files\\MPSSoft\\MasterSCADA 4D 1.3\\bin', 'ms4d.exe');
export const projectsDir = () => process.env.MASTERSCADA_PROJECTS || process.env.MS4_PROJECTS_DIR ||
  path.join(process.env.PUBLIC || 'C:\\Users\\Public', 'Documents', 'MasterSCADA4D1.3', 'Projects');

const exists = f => access(f).then(() => true, () => false);
const same = (a, b) => path.resolve(a).toLowerCase() === path.resolve(b).toLowerCase();
const sleep = ms => new Promise(r => setTimeout(r, ms));

// A project is a folder with <name>.fdb inside.
const database = folder => path.join(folder, path.basename(folder) + '.fdb');

export async function projects() {
  const dir = projectsDir(), open = (await listSessions()).filter(s => s.location), rows = [];
  for (const e of await readdir(dir, { withFileTypes: true }).catch(() => [])) {
    if (!e.isDirectory()) continue;
    const folder = path.join(dir, e.name), db = await stat(database(folder)).catch(() => null);
    if (!db) continue;
    rows.push({ name: e.name, mb: Math.round(db.size / 1048576), changed: new Date(db.mtime - db.mtime.getTimezoneOffset() * 60000).toISOString().slice(0, 16),
      open: open.some(s => same(s.location, folder)) || undefined });
  }
  const elsewhere = open.filter(s => !same(path.dirname(s.location), dir)).map(s => ({ name: s.project, folder: s.location, open: true }));
  return { folder: dir, projects: [...rows, ...elsewhere] };
}

async function folderOf(project) {
  const folder = path.isAbsolute(project) ? path.resolve(project) : path.join(projectsDir(), project);
  if (await exists(database(folder))) return folder;
  const { projects: known } = await projects();
  throw Error(`Нет проекта '${project}' (ожидался файл ${database(folder)}). Есть: ${known.map(p => p.name).join(', ') || 'ничего'}.`);
}

// Titles of the visible windows of a process: a question the editor asks before opening (conversion, busy project, licence)
// is a window of its own, and nobody is there to answer it.
const TITLES = `Add-Type -TypeDefinition 'using System;using System.Text;using System.Collections.Generic;using System.Runtime.InteropServices;public static class W{delegate bool F(IntPtr h,IntPtr l);[DllImport("user32.dll")]static extern bool EnumWindows(F f,IntPtr l);[DllImport("user32.dll")]static extern bool IsWindowVisible(IntPtr h);[DllImport("user32.dll")]static extern uint GetWindowThreadProcessId(IntPtr h,out uint p);[DllImport("user32.dll",CharSet=CharSet.Unicode)]static extern int GetWindowText(IntPtr h,StringBuilder s,int n);public static List<string> Of(uint pid){var r=new List<string>();EnumWindows((h,l)=>{uint p;GetWindowThreadProcessId(h,out p);if(p==pid&&IsWindowVisible(h)){var s=new StringBuilder(256);GetWindowText(h,s,256);if(s.Length>0)r.Add(s.ToString());}return true;},IntPtr.Zero);return r;}}';[Console]::OutputEncoding=[Text.Encoding]::UTF8;[W]::Of(PID)`;
export const dialogTitle = titles => titles.map(t => t.trim()).find(t => t && !/^MasterSCADA 4D/i.test(t)) ?? null;
const windowTitles = pid => new Promise(done => execFile('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', TITLES.replace('PID', String(pid))],
  { windowsHide: true, timeout: 15000 }, (e, out) => done(e ? [] : String(out).split(/\r?\n/))));

export async function openProject(project, timeoutMs = 120000) {
  if (!project) throw Error('Укажите project — имя проекта или путь к его папке.');
  const folder = await folderOf(project);
  const session = async () => (await listSessions()).find(s => s.location && same(s.location, folder));
  const row = s => ({ project: s.project, location: s.location, pid: s.pid });
  const already = await session();
  if (already) return { ...row(already), alreadyOpen: true };
  const exe = EXE();
  if (!await exists(exe)) throw Error(`Не найден ${exe}. Папку bin можно задать переменной MASTERSCADA_BIN.`);
  const started = performance.now();
  const child = spawn(exe, ['/o', folder], { detached: true, stdio: 'ignore', cwd: path.dirname(exe) });
  let asked = null, checkAt = 25000, failed; child.once('error', e => { failed = e; }); child.unref();
  while (performance.now() - started < timeoutMs) {
    if (failed) throw Error(`Редактор не запустился: ${failed.message}`);
    const s = await session();
    if (s) return { ...row(s), ms: Math.round(performance.now() - started) };
    // Loading shows windows too, so only a title that is still there at the next look counts as a question.
    if (performance.now() - started > checkAt) {
      const title = dialogTitle(await windowTitles(child.pid));
      if (title && title === asked) throw Error(`Редактор (pid ${child.pid}) ждёт ответа в окне «${title}»: ответьте в нём, проект не открыт.`);
      asked = title;
      checkAt = performance.now() - started + 8000;
    }
    await sleep(500);
  }
  throw Error(`Проект не открылся за ${Math.round(timeoutMs / 1000)} с: возможно, редактор (pid ${child.pid}) показывает диалог (проект занят, конвертация, лицензия).`);
}

export async function closeProject(project, { save, discard } = {}) {
  if (save && discard) throw Error('Задайте что-то одно: save или discard.');
  const { pid, ...result } = await editorCall('close', { save, discard }, { project });
  const alive = () => { try { process.kill(pid, 0); return true; } catch (e) { return e.code === 'EPERM'; } };
  for (let i = 0; i < 60 && alive(); i++) await sleep(250);
  return { ...result, pid, exited: !alive() };
}
