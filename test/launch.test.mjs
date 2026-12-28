import test from 'node:test';
import assert from 'node:assert/strict';
import os from 'node:os';
import path from 'node:path';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';

const root = await mkdtemp(path.join(os.tmpdir(), 'ms4-launch-'));
process.env.MASTERSCADA_PROJECTS = path.join(root, 'Projects');
process.env.MASTERSCADA_BIN = path.join(root, 'bin');
process.env.MS4_EDITOR_SESSIONS = path.join(root, 'sessions');
const { projects, openProject, closeProject } = await import('../src/launch.mjs');
test.after(() => rm(root, { recursive: true, force: true }));

await mkdir(path.join(root, 'Projects', 'PV'), { recursive: true });
await mkdir(path.join(root, 'Projects', 'не проект'), { recursive: true });
await mkdir(path.join(root, 'sessions'));
await writeFile(path.join(root, 'Projects', 'PV', 'PV.fdb'), 'x');

test('only folders with a database are projects', async () => {
  const r = await projects();
  assert.deepEqual(r.projects.map(p => p.name), ['PV']);
  assert.equal(r.projects[0].open, undefined);
});

test('an unknown project is refused with the list of known ones, before anything is started', async () => {
  await assert.rejects(openProject('PVV'), /Нет проекта 'PVV'.*Есть: PV/s);
  await assert.rejects(openProject('PV'), /Не найден .*ms4d\.exe/);
  await assert.rejects(openProject(), /Укажите project/);
});

test('a project already open is not opened twice', async () => {
  const token = 'a'.repeat(32), location = path.join(root, 'Projects', 'PV');
  await writeFile(path.join(root, 'sessions', token + '.json'), JSON.stringify({ protocol: 2, token, pid: process.pid, pipe: `masterscada-mcp2-${process.pid}`, project: 'PV', location }));
  assert.deepEqual(await openProject('pv'), { project: 'PV', location, pid: process.pid, alreadyOpen: true });
  assert.equal((await projects()).projects[0].open, true);
});

test('save and discard together are refused', () => assert.rejects(closeProject('PV', { save: true, discard: true }), /что-то одно/));
