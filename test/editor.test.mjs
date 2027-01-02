// Pipe-client tests against a fake add-in (no MasterSCADA needed).
import test from 'node:test';
import assert from 'node:assert/strict';
import os from 'node:os';
import path from 'node:path';
import net from 'node:net';
import { mkdtemp, writeFile, rm } from 'node:fs/promises';

const dir = await mkdtemp(path.join(os.tmpdir(), 'ms4-sessions-'));
process.env.MS4_EDITOR_SESSIONS = dir;
process.env.MS4_EDITOR_TEST_SOCKETS = dir;
const { editorCall, listSessions, closeEditor } = await import('../src/editor.mjs');

const pipeName = `masterscada-mcp2-${process.pid}`;
const pipePath = process.platform === 'win32' ? `\\\\.\\pipe\\${pipeName}` : path.join(dir, pipeName + '.sock');
const token = 'a'.repeat(32);
let projectId = 'P1', calls = [], connections = 0;

// Fake add-in: same line protocol as EditorAddin.cs.
const server = net.createServer(socket => {
  connections++;
  let buf = '';
  socket.on('error', () => {});   // the client may drop the connection mid-reply (project switch)
  socket.on('data', d => {
    buf += d.toString('utf8');
    let i;
    while ((i = buf.indexOf('\n')) >= 0) {
      const req = JSON.parse(buf.slice(0, i)); buf = buf.slice(i + 1);
      calls.push(req);
      let res;
      if (req.token !== token) res = { id: req.id, ok: false, error: 'Неверный токен сессии.' };
      else if (req.projectId !== projectId) res = { id: req.id, ok: false, error: 'Открыт другой проект', code: 'project-changed' };
      else if (req.method === 'slow') { setTimeout(() => socket.write(JSON.stringify({ id: req.id, ok: true, result: { done: true } }) + '\n'), 150); continue; }
      else if (req.method === 'boom') res = { id: req.id, ok: false, error: 'Операция #0 (set): нет свойства' };
      else res = { id: req.id, ok: true, ms: 1, result: { method: req.method, args: req.args, text: 'Кириллица '.repeat(5000) } };
      // Split the reply into small chunks to exercise reassembly of multi-byte characters.
      const bytes = Buffer.from(JSON.stringify(res) + '\n');
      for (let k = 0; k < bytes.length; k += 7) socket.write(bytes.subarray(k, k + 7));
    }
  });
});
await new Promise(r => server.listen(pipePath, r));
const register = id => writeFile(path.join(dir, token + '.json'), JSON.stringify({
  protocol: 2, token, pipe: pipeName, pid: process.pid, projectId: id, project: 'Тест', location: 'X' }));

test.after(async () => { closeEditor(); server.close(); await rm(dir, { recursive: true, force: true }); });

test('discovers the live session and multiplexes calls on one connection', async () => {
  await register('P1');
  assert.equal((await listSessions()).length, 1);
  const [a, b] = await Promise.all([editorCall('find', { query: 'Окно' }), editorCall('tree', {})]);
  assert.equal(a.method, 'find');
  assert.equal(a.args.query, 'Окно');
  assert.equal(b.method, 'tree');
  assert.ok(a.text.startsWith('Кириллица Кириллица'));
  assert.ok(calls.every(c => c.token === token && c.projectId === 'P1'));
});

test('parallel first calls share one connection, and every write gets its own answer', async () => {
  closeEditor(); connections = 0; calls = [];
  const r = await Promise.allSettled(['edit', 'edit', 'status', 'find'].map(m => editorCall(m, {})));
  assert.deepEqual(r.map(x => x.status), Array(4).fill('fulfilled'), r.map(x => x.reason?.message).join());
  assert.equal(connections, 1);
  assert.equal(calls.filter(c => c.method === 'edit').length, 2);
});

test('a project switch does not take the answer from a call in flight', async () => {
  const slow = editorCall('slow', {});
  await new Promise(r => setTimeout(r, 40));
  projectId = 'P0';
  await assert.rejects(editorCall('edit', {}), /другой проект/);   // drops the connection for new calls only
  projectId = 'P1';
  assert.deepEqual(await slow, { done: true });
});

test('a request over the limit of the add-in is refused with the reason, and the connection lives on', async () => {
  await assert.rejects(editorCall('find', { query: 'я'.repeat(17 << 20) }), /Запрос 34\.0 МБ.*до 32 МБ/);
  assert.equal((await editorCall('find', {})).method, 'find');
});

test('editor errors are returned as messages', async () => {
  await assert.rejects(editorCall('boom', {}), /нет свойства/);
});

test('read-only calls follow a project switch; writes do not', async () => {
  projectId = 'P2'; await register('P2');
  await assert.rejects(editorCall('edit', { ops: [] }), /другой проект/);
  const r = await editorCall('find', {});   // reconnects with the new registration
  assert.equal(r.method, 'find');
  projectId = 'P3'; await register('P3');
  const w = await editorCall('window', { id: 1 });   // read-only → transparently retried
  assert.equal(w.method, 'window');
});

test('ignores registrations of dead processes and old protocol', async () => {
  await writeFile(path.join(dir, 'b'.repeat(32) + '.json'), JSON.stringify({ protocol: 2, token: 'b'.repeat(32), pipe: 'masterscada-mcp2-1', pid: 999999999, project: 'X' }));
  await writeFile(path.join(dir, 'c'.repeat(32) + '.json'), JSON.stringify({ protocol: 1, session: 'c'.repeat(32), pipe: 'masterscada-mcp-1', pid: process.pid }));
  // A crashed editor: the file is left, the pid now belongs to a living process, the pipe is gone.
  if (process.platform === 'win32')
    await writeFile(path.join(dir, 'd'.repeat(32) + '.json'), JSON.stringify({ protocol: 2, token: 'd'.repeat(32), pipe: 'masterscada-mcp2-4', pid: process.pid, project: 'Y' }));
  assert.deepEqual((await listSessions()).map(s => s.token), [token]);
  await assert.rejects(editorCall('find', {}, { project: 'Y' }), e => e.code === 'PROJECT_NOT_OPEN');
});
