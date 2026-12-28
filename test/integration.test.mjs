import test from 'node:test';
import assert from 'node:assert/strict';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { mkdtemp, mkdir, writeFile, readFile, rm } from 'node:fs/promises';
import { createServer } from 'node:net';
import { X509Certificate } from 'node:crypto';
import { Client } from '@modelcontextprotocol/sdk/client/index.js';
import { StdioClientTransport } from '@modelcontextprotocol/sdk/client/stdio.js';
import iconv from 'iconv-lite';
import * as ua from 'node-opcua';

const entry = fileURLToPath(new URL('../src/server.mjs', import.meta.url));
async function fixture(t, env = {}) {
  const tmp = await mkdtemp(path.join(os.tmpdir(), 'ms4-test-'));
  const cleanups = [];
  t.after(async () => {
    for (const fn of cleanups.reverse()) await fn();
    if (path.dirname(tmp) === path.resolve(os.tmpdir()) && path.basename(tmp).startsWith('ms4-test-'))
      await rm(tmp, {recursive:true, force:true, maxRetries:4});
  });
  const client = new Client({ name:'integration', version:'1.0' });
  const transport = new StdioClientTransport({ command:process.execPath, args:[entry],
    env:{...process.env, MS4_ENDPOINT:'', MS4_USERNAME:'', MS4_PASSWORD:'', MS4_PROJECT_CACHE:tmp,
      MS4_PKI:path.join(tmp,'client-pki'), MS4_EXCHANGE:tmp, ...env}, stderr:'pipe' });
  await client.connect(transport);
  cleanups.push(() => client.close());
  const call = async (name, args = {}) => {
    const r = await client.callTool({name, arguments:args});
    if (r.isError) throw Error(r.content[0].text);
    return JSON.parse(r.content[0].text);
  };
  return {tmp, client, call, cleanups};
}
test('stdio: снимок проекта, CSV в Windows-1251 и защита исходника', async t => {
  const { tmp, client, call } = await fixture(t);
  const tools = (await client.listTools()).tools;
  assert.equal(tools.length, 27);
  for (const n of ['editor_links', 'editor_compare']) assert.equal(tools.find(t=>t.name===n).annotations.readOnlyHint, true);
  const ops = JSON.stringify(tools.find(t=>t.name==='editor_edit').inputSchema);
  for (const o of ['instance', 'copyprops', 'relink', 'dryRun', 'times', 'opsFile', 'verbose', 'remap', '"st"', '"clear"', '"action"', '"style"', 'quiet', 'createdFile', 'chunk']) assert.ok(ops.includes(o), o);
  assert.equal(tools.find(t=>t.name==='editor_edit').annotations.destructiveHint,true);
  assert.equal(tools.find(t=>t.name==='editor_window').annotations.readOnlyHint,true);
  const cfg = path.join(tmp, 'Стенд', 'Debug', 'ARM', 'cfg');
  await mkdir(cfg, {recursive:true});
  await writeFile(path.join(cfg,'ProjInfo.json'), JSON.stringify({ ProjectName:'Стенд', NodeName:'АРМ' }));
  await writeFile(path.join(cfg,'VMInfo.json'), JSON.stringify({ projectTree:[{Name:'АРМ',Childs:[{ID:37,Name:'Насос',Type:'Object'}]}] }));
  const [b] = await call('project_list');
  assert.equal((await call('project_elements',{build:b.build,query:'насос'})).rows[0].path,'АРМ/Насос');
  const file = 'теги.csv', original = iconv.encode('ID;Имя;Комментарий\r\n37;Насос;"первая; строка"\r\n','win1251');
  await writeFile(path.join(tmp,file),original);
  assert.deepEqual(await call('project_tables'),[file]);
  const view = await call('project_table_read',{file,query:'насос'});
  const args = {file,output:'patch.csv',sha256:view.sha256,edits:[{row:1,column:2,expected:'первая; строка',value:'Давление'}]};
  await call('project_table_patch',args);
  assert.match(iconv.decode(await readFile(path.join(tmp,args.output)),'win1251'), /37;Насос;Давление\r\n$/);
  assert.deepEqual(await readFile(path.join(tmp,file)),original);
  await assert.rejects(call('project_table_patch',args),/EEXIST/);
  await assert.rejects(call('project_table_patch',{...args,sha256:'0'.repeat(64)}),/изменился/);
  await assert.rejects(call('project_table_read',{file:'../outside.csv'}),/простое имя/);
  await assert.rejects(call('opc_read',{nodeIds:['i=2258']}),/MS4_ENDPOINT/);
});

test('stdio → OPC UA: защищённый канал, дерево и пакетное чтение', {timeout:90000}, async t => {
  const probe = createServer();
  await new Promise((ok,fail) => probe.once('error',fail).listen(0,'127.0.0.1',ok));
  const port = probe.address().port;
  await new Promise(ok => probe.close(ok));
  const endpoint = 'opc.tcp://localhost:' + port + '/Test';
  const {tmp,call,cleanups} = await fixture(t,{MS4_ENDPOINT:endpoint,MS4_SECURITY:'SignAndEncrypt'});
  const manager = sub => new ua.OPCUACertificateManager({rootFolder:path.join(tmp,sub),automaticallyAcceptUnknownCertificate:true});
  const sim = new ua.OPCUAServer({port,hostname:'localhost',host:'127.0.0.1',resourcePath:'/Test',
    securityPolicies:[ua.SecurityPolicy.Basic256Sha256], securityModes:[ua.MessageSecurityMode.SignAndEncrypt],
    serverCertificateManager:manager('server-pki'), userCertificateManager:manager('user-pki')});
  await sim.initialize();
  cleanups.push(() => sim.shutdown(0));
  const space = sim.engine.addressSpace, ns = space.getOwnNamespace();
  const folder = ns.addFolder(space.rootFolder.objects,{browseName:'Process'});
  const tag = ns.addVariable({componentOf:folder, browseName:'Pressure',dataType:'Double',
    value:new ua.Variant({dataType:ua.DataType.Double,value:3.75})});
  const trusted = path.join(tmp,'client-pki','trusted','certs');
  await mkdir(trusted,{recursive:true});
  await writeFile(path.join(trusted,'test-server.pem'),new X509Certificate(sim.getCertificate()).toString());
  await sim.start();
  const tree = await call('opc_browse',{nodeId:folder.nodeId.toString()});
  assert.equal(tree.rows[0].nodeId,tag.nodeId.toString());
  const values = await call('opc_read',{nodeIds:[tree.rows[0].nodeId,'ns=1;s=Missing']});
  assert.equal(values[0].value,3.75);
  assert.equal(values[0].status,'Good');
  assert.ok(values[0].sourceTimestamp);
  assert.equal(values[1].status,'BadNodeIdUnknown');
});
