// A client drops a tool whose schema is not valid JSON Schema 2020-12, and the session silently loses it.
import test from 'node:test';
import assert from 'node:assert/strict';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import Ajv2020 from 'ajv/dist/2020.js';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js';

test('every tool schema is valid JSON Schema 2020-12', async t => {
  const client = new Client({ name: 'schema', version: '1.0' });
  await client.connect(new StdioClientTransport({ command: process.execPath, args: [path.join(path.dirname(fileURLToPath(import.meta.url)), '../src/server.mjs')] }));
  t.after(() => client.close());
  const { tools } = await client.listTools();
  assert.ok(tools.some(x => x.name === 'editor_edit'));
  const ajv = new (Ajv2020.default ?? Ajv2020)({ strict: false });
  for (const { name, inputSchema } of tools) {
    assert.ok(ajv.validateSchema(inputSchema), `${name}: ${ajv.errorsText(ajv.errors)}`);
    assert.equal(inputSchema.type, 'object', name);
  }
  // Clients approve read-only tools by themselves: whatever writes files or the project must not claim to be one.
  const writers = tools.filter(x => !x.annotations.readOnlyHint).map(x => x.name);
  for (const name of ['editor_edit', 'editor_script', 'editor_text', 'editor_save', 'editor_undo', 'editor_project', 'editor_backup', 'editor_export', 'editor_preview', 'editor_audit', 'editor_compile'])
    assert.ok(writers.includes(name), `${name} пишет на диск или в проект`);
});
