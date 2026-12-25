import path from 'node:path';
import { open, realpath } from 'node:fs/promises';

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
