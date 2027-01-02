// Client for the MasterScadaMcp add-in running inside the MasterSCADA 4D editor.
// One persistent named-pipe connection, requests multiplexed by id.
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { readdir, readFile } from 'node:fs/promises';

const PROTOCOL = 2;
// Methods that may be retried transparently after a reconnect (they do not change the project).
const READ_ONLY = new Set(['status', 'find', 'tree', 'get', 'window', 'links', 'compare', 'types', 'check', 'export', 'preview']);

export const sessionDir = () => process.env.MS4_EDITOR_SESSIONS ||
  path.join(process.env.LOCALAPPDATA || path.join(os.homedir(), 'AppData', 'Local'), 'MasterSCADA-MCP', 'sessions');

const pipePath = name => process.platform === 'win32' ? '\\\\.\\pipe\\' + name
  : path.join(process.env.MS4_EDITOR_TEST_SOCKETS || os.tmpdir(), name + '.sock');

function alive(pid) {
  try { process.kill(pid, 0); return true; } catch (e) { return e.code === 'EPERM'; }
}

// Names of the pipes that exist now, or null when the system does not tell. A registration file outlives an editor that
// crashed, and its pid may belong to another program by then; the pipe disappears with the process.
async function pipes() {
  if (process.platform !== 'win32') return null;
  try { return new Set(await readdir('\\\\.\\pipe\\')); } catch { return null; }
}

export async function listSessions() {
  let files;
  try { files = await readdir(sessionDir()); } catch (e) { if (e.code === 'ENOENT') return []; throw e; }
  const result = [], names = files.length ? await pipes() : null;
  for (const f of files) {
    if (!/^[a-f0-9]{32}\.json$/.test(f)) continue;
    try {
      const s = JSON.parse((await readFile(path.join(sessionDir(), f), 'utf8')).replace(/^﻿/, ''));
      if (s.protocol === PROTOCOL && Number.isSafeInteger(s.pid) && /^masterscada-mcp2-\d+$/.test(s.pipe) && alive(s.pid) && (!names || names.has(s.pipe))) result.push(s);
    } catch { /* half-written or foreign file */ }
  }
  return result;
}

export const versionAtLeast = (v, want) => {
  const a = String(v ?? '0').split('.').map(Number), b = want.split('.').map(Number);
  for (let i = 0; i < b.length; i++) if ((a[i] || 0) !== b[i]) return (a[i] || 0) > b[i];
  return true;
};

const MB = 1 << 20;

class Link {
  constructor(session) { this.session = session; this.pending = new Map(); this.seq = 0; this.chunks = []; this.closed = false; }

  // One attempt per link, shared by everybody who asks while it is being made.
  open(timeoutMs = 5000) {
    return this.ready ??= new Promise((resolve, reject) => {
      const socket = this.socket = net.createConnection(pipePath(this.session.pipe));
      const stop = error => { clearTimeout(timer); this.fail(error); reject(error); };
      const timer = setTimeout(() => stop(Error('Редактор не принимает подключение (занят?). Повторите позже.')), timeoutMs);
      socket.once('connect', () => { clearTimeout(timer); resolve(this); });
      socket.on('error', e => stop(e.code === 'ENOENT'
        ? Object.assign(Error('EDITOR_NOT_RUNNING: редактор MasterSCADA закрыт.'), { code: 'EDITOR_NOT_RUNNING' })
        : Error(`Нет связи с редактором (${e.code || e.message}).`)));
      socket.on('close', () => stop(Error('Связь с редактором прервана. Результат незавершённой операции неизвестен — проверьте проект.')));
      socket.on('data', chunk => this.receive(chunk));
    });
  }

  receive(chunk) {
    let i;
    while ((i = chunk.indexOf(10)) >= 0) {
      this.chunks.push(chunk.subarray(0, i));
      chunk = chunk.subarray(i + 1);
      const line = Buffer.concat(this.chunks).toString('utf8');
      this.chunks = [];
      let msg;
      try { msg = JSON.parse(line); } catch { continue; }
      const p = this.pending.get(msg.id);
      if (!p) continue;
      this.pending.delete(msg.id);
      if (this.retired && !this.pending.size) this.fail(Error('Соединение закрыто'));
      clearTimeout(p.timer);
      if (msg.ok) p.resolve(msg.result);
      else p.reject(Object.assign(Error(msg.error || 'Ошибка редактора'), { remote: true, code: msg.code }));
    }
    if (chunk.length) this.chunks.push(chunk);
  }

  call(method, args, timeoutMs) {
    if (this.closed) return Promise.reject(Error('Связь с редактором закрыта.'));
    const id = ++this.seq;
    const line = JSON.stringify({ id, token: this.session.token, projectId: this.session.projectId, method, args }) + '\n';
    // The add-in reads up to 32 MB a request (8 before 3.9, and then it just drops the connection).
    const limit = !this.session.addinVersion || versionAtLeast(this.session.addinVersion, '3.9') ? 32 : 8, size = Buffer.byteLength(line);
    if (size > limit * MB) return Promise.reject(Error(`Запрос ${(size / MB).toFixed(1)} МБ, а мост принимает до ${limit} МБ. Разделите пакет на несколько (dryRun сервер сам не делит).`));
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(id);
        reject(Error(`Редактор не ответил за ${Math.round(timeoutMs / 1000)} с. Операция могла выполниться — проверьте проект перед повтором.`));
      }, timeoutMs);
      this.pending.set(id, { resolve, reject, timer });
      this.socket.write(line);
    });
  }

  // No new calls; the ones in flight get their answers (an edit already sent is applied, its caller must learn that).
  retire() {
    this.retired = true;
    if (!this.pending.size) this.fail(Error('Соединение закрыто'));
  }

  fail(error) {
    if (this.closed) return;
    this.closed = true;
    for (const p of this.pending.values()) { clearTimeout(p.timer); p.reject(error); }
    this.pending.clear();
    this.socket?.destroy();
  }
}

// Open connections by pipe name: one per editor.
const links = new Map();

function drop(link) { if (links.get(link.session.pipe) === link) links.delete(link.session.pipe); }

async function connect(project) {
  const want = project?.trim().toLowerCase();
  const all = await listSessions();
  const open = all.filter(s => s.project);
  const pick = want ? open.filter(s => s.project.toLowerCase() === want) : open;
  if (pick.length > 1) throw Error(`Открыто несколько редакторов (${pick.map(s => s.project).join(', ')}). Укажите параметр project.`);
  let link;
  if (pick.length) {
    // No await between looking a link up and storing a new one: parallel first calls share the same link.
    link = links.get(pick[0].pipe);
    // A named project opened in the same editor instead of the previous one. Without a name the old link stays: the add-in
    // refuses a write meant for the previous project.
    if (link && want && link.session.projectId !== pick[0].projectId) { drop(link); link.retire(); link = null; }
    if (!link || link.closed) links.set(pick[0].pipe, link = new Link(pick[0]));
  } else {
    // The registration file is being rewritten, or the project was closed: the add-in will say which.
    link = [...links.values()].find(l => !l.closed && (!want || l.session.project?.toLowerCase() === want));
    if (!link) {
      if (!all.length) throw Object.assign(Error('EDITOR_NOT_RUNNING: редактор MasterSCADA не запущен.'), { code: 'EDITOR_NOT_RUNNING' });
      if (want) throw Object.assign(Error(`PROJECT_NOT_OPEN: "${project}" не открыт. Открыты: ${open.map(s => s.project).join(', ') || 'нет проектов'}.`), { code: 'PROJECT_NOT_OPEN' });
      throw Object.assign(Error('NO_PROJECT: в редакторе не открыт проект.'), { code: 'NO_PROJECT' });
    }
  }
  try { return await link.open(); } catch (e) { drop(link); throw e; }
}

const WRITES = new Set(['edit', 'script', 'text']);
export async function editorCall(method, args = {}, { project, timeoutMs = 300000 } = {}) {
  // MASTERSCADA_MCP_BACKUP=0 in the server's env: no ZIP copy before the first write unless a call asks backup:true.
  if (WRITES.has(method) && args.backup === undefined && process.env.MASTERSCADA_MCP_BACKUP === '0') args = { ...args, backup: false };
  for (let attempt = 0; ; attempt++) {
    const link = await connect(project);
    try {
      return await link.call(method, args, timeoutMs);
    } catch (e) {
      const retryable = attempt === 0 && READ_ONLY.has(method) && (e.code === 'project-changed' || (!e.remote && link.closed));
      if (e.code === 'project-changed' || link.closed) { drop(link); link.retire(); }
      if (!retryable) throw e;
    }
  }
}

// The editor session a call would go to (add-in version etc.).
export async function editorSession(project) { return (await connect(project)).session; }

export function closeEditor() {
  for (const link of links.values()) link.fail(Error('Соединение закрыто'));
  links.clear();
}

export async function editorSessions() {
  return (await listSessions()).map(({ project, projectId, location, pid, editorVersion, addinVersion }) =>
    ({ project, projectId, location, pid, editorVersion, addinVersion }));
}
