import os from 'node:os';
import path from 'node:path';
import { access, open, realpath } from 'node:fs/promises';

export async function inside(root, ...parts) {
  const base = await realpath(root);
  const result = await realpath(path.join(base, ...parts));
  const rel = path.relative(base, result);
  if (path.isAbsolute(rel) || rel === '..' || rel.startsWith('..' + path.sep))
    throw Error('Путь ведёт за пределы разрешённой папки');
  return result;
}

export async function readLimited(file, maxBytes) {
  const handle = await open(file, 'r');
  try {
    const stat = await handle.stat();
    if (!stat.isFile() || stat.size > maxBytes) throw Error('Неподдерживаемый размер или тип файла');
    const data = Buffer.alloc(stat.size);
    let n = 0;
    while (n < data.length) {
      const { bytesRead } = await handle.read(data, n, data.length - n, n);
      if (!bytesRead) throw Error('Файл изменился при чтении');
      n += bytesRead;
    }
    return data;
  } finally { await handle.close(); }
}

// Output files named by the caller. A file that is already there is replaced only when this server wrote it, it lies in a
// folder for such files, or the caller says so: a mistyped path must not cost the user a document.
const written = new Set();
const under = (file, dir) => { const rel = path.relative(path.resolve(dir), file); return rel !== '' && !rel.startsWith('..') && !path.isAbsolute(rel); };
export async function mayWrite(file, overwrite = false) {
  const full = path.resolve(file), key = full.toLowerCase();
  const own = [os.tmpdir(), path.join(process.env.LOCALAPPDATA || path.join(os.homedir(), 'AppData', 'Local'), 'MasterSCADA-MCP')];
  if (!overwrite && !written.has(key) && !own.some(d => under(full, d)) && await access(full).then(() => true, () => false))
    throw Error(`Файл '${full}' уже есть. Передайте overwrite=true, чтобы заменить его, или укажите другой путь.`);
  written.add(key);
  return full;
}
