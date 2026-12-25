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
const pipePath = process.platform === 'win32' ? `\\\\.\\pipe\\${pipeName}-t${Date.now()}` : path.join(dir, pipeName + '.sock');
const token = 'a'.repeat(32);
let projectId = 'P1', calls = [];

// Fake add-in: same line protocol as EditorAddin.cs.
const server = net.createServer(socket => {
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

// The client derives the pipe path from the registration; point it at the test pipe.
if (process.platform === 'win32') {
  const orig = net.createConnection;
  net.createConnection = (p, ...rest) => orig(String(p).startsWith('\\\\.\\pipe\\masterscada-mcp2-') ? pipePath : p, ...rest);
}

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
  assert.deepEqual((await listSessions()).map(s => s.token), [token]);
});
