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

export async function listSessions() {
  let files;
  try { files = await readdir(sessionDir()); } catch (e) { if (e.code === 'ENOENT') return []; throw e; }
  const result = [];
  for (const f of files) {
    if (!/^[a-f0-9]{32}\.json$/.test(f)) continue;
    try {
      const s = JSON.parse((await readFile(path.join(sessionDir(), f), 'utf8')).replace(/^﻿/, ''));
      if (s.protocol === PROTOCOL && Number.isSafeInteger(s.pid) && /^masterscada-mcp2-\d+$/.test(s.pipe) && alive(s.pid)) result.push(s);
    } catch { /* half-written or foreign file */ }
  }
  return result;
}

class Link {
  constructor(session) { this.session = session; this.pending = new Map(); this.seq = 0; this.chunks = []; this.closed = false; }

  open(timeoutMs = 5000) {
    return new Promise((resolve, reject) => {
      const socket = net.createConnection(pipePath(this.session.pipe));
      const timer = setTimeout(() => { socket.destroy(); reject(Error('Редактор не принимает подключение (занят?). Повторите позже.')); }, timeoutMs);
      socket.once('connect', () => { clearTimeout(timer); this.socket = socket; resolve(this); });
      socket.on('error', e => { clearTimeout(timer); this.fail(Error(`Нет связи с редактором (${e.code || e.message}).`)); reject(e); });
      socket.on('close', () => this.fail(Error('Связь с редактором прервана. Результат незавершённой операции неизвестен — проверьте проект.')));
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
      clearTimeout(p.timer);
      if (msg.ok) p.resolve(msg.result);
      else p.reject(Object.assign(Error(msg.error || 'Ошибка редактора'), { remote: true, code: msg.code }));
    }
    if (chunk.length) this.chunks.push(chunk);
  }

  call(method, args, timeoutMs) {
    if (this.closed) return Promise.reject(Error('Связь с редактором закрыта.'));
    const id = ++this.seq;
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        this.pending.delete(id);
        reject(Error(`Редактор не ответил за ${Math.round(timeoutMs / 1000)} с. Операция могла выполниться — проверьте проект перед повтором.`));
      }, timeoutMs);
      this.pending.set(id, { resolve, reject, timer });
      this.socket.write(JSON.stringify({ id, token: this.session.token, projectId: this.session.projectId, method, args }) + '\n');
    });
  }

  fail(error) {
    if (this.closed) return;
    this.closed = true;
    for (const p of this.pending.values()) { clearTimeout(p.timer); p.reject(error); }
    this.pending.clear();
    this.socket?.destroy();
  }
}

let current = null;

async function connect(project) {
  const want = project?.trim().toLowerCase();
  if (current && !current.closed && (!want || current.session.project?.toLowerCase() === want)) return current;
  const all = await listSessions();
  const open = all.filter(s => s.project);
  const pick = want ? open.filter(s => s.project.toLowerCase() === want) : open;
  if (pick.length === 0) {
    if (!all.length) throw Object.assign(Error('EDITOR_NOT_RUNNING: редактор MasterSCADA не запущен.'), { code: 'EDITOR_NOT_RUNNING' });
    if (want) throw Object.assign(Error(`PROJECT_NOT_OPEN: "${project}" не открыт. Открыты: ${open.map(s => s.project).join(', ') || 'нет проектов'}.`), { code: 'PROJECT_NOT_OPEN' });
    throw Object.assign(Error('NO_PROJECT: в редакторе не открыт проект.'), { code: 'NO_PROJECT' });
  }
  if (pick.length > 1) throw Error(`Открыто несколько редакторов (${pick.map(s => s.project).join(', ')}). Укажите параметр project.`);
  current?.fail(Error('Переключение редактора'));
  current = await new Link(pick[0]).open();
  return current;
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
      if (e.code === 'project-changed' || link.closed) { link.fail(e); if (current === link) current = null; }
      if (!retryable) throw e;
    }
  }
}

// The editor session a call would go to (add-in version etc.).
export async function editorSession(project) { return (await connect(project)).session; }

export function closeEditor() {
  current?.fail(Error('Соединение закрыто'));
  current = null;
}

export async function editorSessions() {
  return (await listSessions()).map(({ project, projectId, location, pid, editorVersion, addinVersion }) =>
    ({ project, projectId, location, pid, editorVersion, addinVersion }));
}
