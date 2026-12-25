import path from 'node:path';
import os from 'node:os';
import { mkdir } from 'node:fs/promises';
import * as ua from 'node-opcua';

const { AttributeIds, BrowseDirection, DataType, MessageSecurityMode, NodeClass, OPCUAClient,
  OPCUACertificateManager, SecurityPolicy, UserTokenType, resolveNodeId } = ua;
let busy = false;
async function sessionCall(work) {
  const endpoint = process.env.MS4_ENDPOINT;
  if (!endpoint) throw Error('Для подключения к узлу задайте MS4_ENDPOINT=opc.tcp://имя:порт');
  const url = new URL(endpoint);
  if (url.protocol !== 'opc.tcp:' || !url.hostname || !url.port || url.username || url.password || url.search || url.hash)
    throw Error('MS4_ENDPOINT должен содержать адрес opc.tcp://имя:порт без учётных данных');
  const mode = process.env.MS4_SECURITY || 'SignAndEncrypt';
  if (!['SignAndEncrypt','None'].includes(mode)) throw Error('MS4_SECURITY: укажите SignAndEncrypt или None');
  const user = process.env.MS4_USERNAME, password = process.env.MS4_PASSWORD;
  if (!!user !== !!password || (user && mode === 'None')) throw Error('Для логина и пароля необходимы обе переменные и SignAndEncrypt');
  if (busy) throw Error('Уже выполняется запрос к OPC UA. Повторите после его завершения.');
  busy = true;
  let client;
  try {
    const rootFolder = process.env.MS4_PKI || path.join(os.homedir(), '.masterscada-mcp', 'pki');
    await mkdir(rootFolder, { recursive: true });
    const cm = new OPCUACertificateManager({ rootFolder, automaticallyAcceptUnknownCertificate: false });
    client = OPCUAClient.create({ applicationName: 'MasterSCADA-MCP', clientCertificateManager: cm,
      securityMode: MessageSecurityMode[mode], securityPolicy: mode === 'None' ? SecurityPolicy.None : SecurityPolicy.Basic256Sha256,
      connectionStrategy: { maxRetry: 0 }, transportTimeout: 6000, defaultTransactionTimeout: 8000,
      requestedSessionTimeout: 30000, endpointMustExist: true });
    await client.connect(endpoint);
    const session = await client.createSession(user ? { type: UserTokenType.UserName, userName: user, password } : undefined);
    try { return await work(session); } finally { await session.close(); }
  } finally {
    try { if (client) await client.disconnect(); } finally { busy = false; }
  }
}
export function browse({ nodeId = 'i=85', offset = 0, limit = 50 }) {
  const parent = resolveNodeId(nodeId);
  return sessionCall(async session => {
    session.requestedMaxReferencesPerNode = 100;
    let page = await session.browse({ nodeId: parent, browseDirection: BrowseDirection.Forward,
      referenceTypeId: 'HierarchicalReferences', includeSubtypes: true, resultMask: 63 });
    const rows = [];
    let index = 0;
    for (;;) {
      if (!page.statusCode.isGood()) throw Error(page.statusCode.toString());
      for (const ref of page.references || []) {
        if (index++ < offset) continue;
        if (rows.length === limit) return { rows, nextOffset: offset + limit };
        rows.push({ nodeId: ref.nodeId.toString(), browseName: ref.browseName.toString(),
          name: ref.displayName.text, nodeClass: NodeClass[ref.nodeClass] });
      }
      if (!page.continuationPoint?.length) return { rows, nextOffset: null };
      page = await session.browseNext(page.continuationPoint, false);
    }
  });
}
function valueOf(v) {
  if (v == null) return null;
  if (typeof v === 'bigint') return v.toString();
  if (Buffer.isBuffer(v)) return { base64: v.toString('base64') };
  if (ArrayBuffer.isView(v) || Array.isArray(v)) return Array.from(v, valueOf);
  if (typeof v === 'number' && !Number.isFinite(v)) return String(v);
  return v;
}
export function readTags({ nodeIds }) {
  const nodes = nodeIds.map(id => ({ nodeId: resolveNodeId(id), attributeId: AttributeIds.Value }));
  return sessionCall(async session => {
    const values = await session.read(nodes);
    return values.map((v, i) => ({ nodeId: nodeIds[i], status: v.statusCode.name,
      dataType: DataType[v.value?.dataType], value: valueOf(v.value?.value),
      sourceTimestamp: v.sourceTimestamp, serverTimestamp: v.serverTimestamp }));
  });
}
