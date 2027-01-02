import test from 'node:test';
import assert from 'node:assert/strict';
import os from 'node:os';
import path from 'node:path';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { mayWrite } from '../src/files.mjs';

test('an existing file outside the service folders is not replaced without overwrite', async t => {
  const dir = await mkdtemp(path.join(os.tmpdir(), 'ms4-files-')), temp = path.join(dir, 'temp');
  await mkdir(temp);
  const saved = { ...process.env };
  t.after(async () => { Object.assign(process.env, saved); await rm(dir, { recursive: true, force: true }); });
  // The temporary folder is one of the allowed ones: move it aside, so that `dir` is an ordinary folder wherever the test runs.
  Object.assign(process.env, { TEMP: temp, TMP: temp, TMPDIR: temp, LOCALAPPDATA: path.join(dir, 'local') });
  const doc = path.join(dir, 'report.txt'), scratch = path.join(temp, 'x.txt');
  await mayWrite(path.join(dir, 'new.txt'));
  await writeFile(doc, 'x');
  await assert.rejects(mayWrite(doc), /уже есть.*overwrite=true/);
  await mayWrite(doc, true);
  await mayWrite(doc);   // written by this server before
  await writeFile(scratch, 'x');
  await mayWrite(scratch);
});
