// editor_backup without a running editor: zip of the project folder (Cache excluded — it is the editor's XML cache of
// windows and is rebuilt), refused while the project is open in an editor or its Firebird databases are in use.
import os from 'node:os';
import path from 'node:path';
import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import { open, readdir, stat, mkdir } from 'node:fs/promises';
import { listSessions } from './editor.mjs';

const run = promisify(execFile);
export const projectsDir = () => process.env.MS4_PROJECTS_DIR || 'C:\\Users\\Public\\Documents\\MasterSCADA4D1.3\\Projects';
const backupsDir = () => path.join(process.env.LOCALAPPDATA || path.join(os.homedir(), 'AppData', 'Local'), 'MasterSCADA-MCP', 'backups');
const tarExe = () => process.platform === 'win32' ? path.join(process.env.SystemRoot || 'C:\\Windows', 'System32', 'tar.exe') : 'tar';
const SKIP = 'Cache';

async function* files(dir, top = true) {
  for (const e of await readdir(dir, { withFileTypes: true })) {
    if (top && e.name === SKIP) continue;
    const p = path.join(dir, e.name);
    if (e.isDirectory()) yield* files(p, false); else yield p;
  }
}

export async function folderBackup(project, file) {
  if (!project) throw Error('Укажите project — имя проекта или путь к его папке.');
  const dir = path.resolve(/[\\/]/.test(project) ? project : path.join(projectsDir(), project));
  let st;
  try { st = await stat(dir); } catch { throw Error(`Нет папки проекта '${dir}'.`); }
  if (!st.isDirectory()) throw Error(`'${dir}' — не папка.`);
  const same = p => p && path.resolve(p).toLowerCase() === dir.toLowerCase();
  const openIn = (await listSessions()).find(s => same(s.location));
  if (openIn) throw Error(`Проект открыт в редакторе (pid ${openIn.pid}): вызовите editor_backup без offline — копия будет сделана редактором.`);

  let count = 0, size = 0;
  for await (const f of files(dir)) {
    count++;
    size += (await stat(f)).size;
    if (!/\.fdb$/i.test(f)) continue;
    // Firebird keeps its databases open exclusively; a write-open fails while the runtime or a server uses them.
    let h;
    try { h = await open(f, 'r+'); }
    catch (e) { throw Error(`База '${path.relative(dir, f)}' занята (${e.code}). Остановите исполнительную систему или сервер Firebird, который её держит.`); }
    finally { await h?.close(); }
  }
  const name = path.basename(dir);
  const stamp = new Date().toISOString().replace(/[-:]/g, '').replace('T', '-').slice(0, 15);
  const out = path.resolve(file || path.join(backupsDir(), `${stamp}-${name.replace(/[<>:"/\\|?*]/g, '_')}.zip`));
  await mkdir(path.dirname(out), { recursive: true });
  try {
    await run(tarExe(), ['-a', '-c', '-f', out, '--options', 'hdrcharset=UTF-8', '--exclude', `${name}/${SKIP}`, '-C', path.dirname(dir), name], { maxBuffer: 16 << 20, timeout: 1800000 });
  } catch (e) { throw Error(`Архивация не удалась: ${(e.stderr || e.message).toString().trim().slice(0, 500)}`); }
  return { file: out, bytes: (await stat(out)).size, files: count, sourceBytes: size, skipped: SKIP, editor: false };
}
