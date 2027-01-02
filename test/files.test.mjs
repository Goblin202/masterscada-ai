import test from 'node:test';
import assert from 'node:assert/strict';
import os from 'node:os';
import path from 'node:path';
import { mkdtemp, rm, writeFile } from 'node:fs/promises';
import { mayWrite } from '../src/files.mjs';

test('an existing file outside the service folders is not replaced without overwrite', async t => {
  const dir = await mkdtemp(path.join(process.cwd(), '.tmp-files-'));
  t.after(() => rm(dir, { recursive: true, force: true }));
  const doc = path.join(dir, 'report.txt');
  await mayWrite(path.join(dir, 'new.txt'));
  await writeFile(doc, 'x');
  await assert.rejects(mayWrite(doc), /уже есть.*overwrite=true/);
  await mayWrite(doc, true);
  await mayWrite(doc);   // written by this server before
  await writeFile(path.join(os.tmpdir(), 'ms4-files-test.txt'), 'x');
  await mayWrite(path.join(os.tmpdir(), 'ms4-files-test.txt'));
  await rm(path.join(os.tmpdir(), 'ms4-files-test.txt'));
});
