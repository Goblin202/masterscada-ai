import { readdir } from 'node:fs/promises';
import path from 'node:path';
import { inside, readLimited } from './files.mjs';

const root = process.env.MS4_PROJECT_CACHE || (process.env.APPDATA &&
  path.join(process.env.APPDATA, 'MPSSoft', 'MasterSCADA4D1.3', 'ProjectsServiceData'));
async function dirs(folder) {
  try { return (await readdir(folder, { withFileTypes: true })).filter(e => e.isDirectory()).map(e => e.name); }
  catch (e) { if (e.code === 'ENOENT') return []; throw e; }
}
export async function builds() {
  const result = [];
  if (!root) return result;
  for (const project of await dirs(root)) {
    for (const node of await dirs(path.join(root, project, 'Debug'))) {
      const parts = [project, 'Debug', node, 'cfg'];
      try {
        const file = await inside(root, ...parts, 'ProjInfo.json');
        const meta = JSON.parse((await readLimited(file, 1024 * 1024)).toString('utf8').replace(/^\uFEFF/, ''));
        result.push({ build: project + '/' + node, project: meta.ProjectName, projectId: meta.ProjectId,
          node: meta.NodeName, version: meta.VersionEditsInfo });
      } catch (e) { if (e.code !== 'ENOENT') throw e; }
    }
  }
  return result;
}
export async function elements({ build, query = '', offset = 0, limit = 50 }) {
  if (!(await builds()).some(p => p.build === build)) throw Error('Неизвестная сборка. См. project_list.');
  const [project, node] = build.split('/');
  const file = await inside(root, project, 'Debug', node, 'cfg', 'VMInfo.json');
  const vm = JSON.parse((await readLimited(file, 64 * 1024 * 1024)).toString('utf8').replace(/^\uFEFF/, ''));
  if (!Array.isArray(vm.projectTree)) throw Error('Неизвестный формат VMInfo.json');
  const stack = vm.projectTree.map(item => [item, '']).reverse();
  const needle = query.toLowerCase(), rows = [];
  let count = 0;
  while (stack.length) {
    const [item, parent] = stack.pop();
    const name = parent ? parent + '/' + item.Name : item.Name;
    if (name.toLowerCase().includes(needle)) {
      if (count >= offset && rows.length < limit) rows.push({ path: name, id: item.ID, type: item.Type, accessOpcUa: item.AccessOPCUA });
      count++;
    }
    for (let i = (item.Childs?.length ?? 0) - 1; i >= 0; i--) stack.push([item.Childs[i], name]);
  }
  return { build, source: 'VMInfo.json (снимок сборки)', total: count, rows };
}
