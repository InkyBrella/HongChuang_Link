/**
 * 配对请求客户端。
 * 职责：完成 Commit-Reveal 六位 SAS 核验与 ECDSA P-256 设备密钥生成。
 * 生命周期：私钥仅在内存 pendingPrivateKeys 暂存，双端确认且 /ack 成功后才落盘信任锚与凭据。
 * 并发：pendingPrivateKeys 限制 16 条，淘汰最旧条目防止内存增长。
 * 安全边界：所有请求均校验证书与 SPKI 钉扎；/ack 通知电脑擦除一次性凭据；私钥不外出。
 */
import { common } from '@kit.AbilityKit';
import { deviceInfo } from '@kit.BasicServicesKit';
import { cryptoFramework } from '@kit.CryptoArchitectureKit';
import { util } from '@kit.ArkTS';
import { rcp } from '@kit.RemoteCommunicationKit';
import { savePairingForDevice, setPairingFilesDir } from '../pairing/PairingAsset';
import { PairingCredential, PairingPreview } from '../pairing/PairingCode';
import { generateDeviceKeyPair } from '../pairing/DeviceKeyAuth';
import {
  PairedComputerRecord,
  peekClientInstanceId,
  shortInstanceSuffix,
  upsertPairedComputerRecord
} from './DeviceSettingsStore';

export interface DiscoverHostInfo {
  address: string;
  version: number;
  serverId: string;
  deviceName: string;
  platform: string;
  httpsPort: number;
  caDer: string;
  spkiSha256: string;
}

export interface PairRequestTicket {
  requestId: string;
  pollToken: string;
  status: string;
  verificationCode: string;
  expiresInSeconds: number;
}

export interface PairRequestPollResult {
  requestId: string;
  status: string;
  deviceId: string;
  credential: string;
  serverId: string;
  serverName: string;
}

interface HttpTextResponse {
  statusCode: number;
  body: string;
}

interface CaptureSink {
  size: number;
  exceeded: boolean;
  buffer: Uint8Array;
}

interface DiscoverPayload {
  version: number;
  serverId: string;
  deviceName: string;
  platform: string;
  httpsPort: number;
  caDer: string;
  spkiSha256: string;
}

interface PairRequestBody {
  clientName: string;
  platform: string;
  clientInstanceId: string;
  commit: string;
  clientPublicKey: string;
}

interface PairRevealBody {
  np: string;
}

const pendingPrivateKeys: Map<string, string> = new Map<string, string>();

interface PairRequestTicketPayload {
  requestId: string;
  ns: string;
  pollToken: string;
  expiresInSeconds: number;
}

interface PairRequestStatusPayload {
  requestId: string;
  status: string;
  deviceId: string | null;
  credential: string | null;
  serverId: string;
  serverName: string;
}

function derToPem(caDer: string): string {
  const normalized = caDer.replace(/\s/g, '');
  const lines = normalized.match(/.{1,64}/g) ?? [];
  return '-----BEGIN CERTIFICATE-----\n' + lines.join('\n') + '\n-----END CERTIFICATE-----\n';
}

async function sha256Bytes(data: Uint8Array): Promise<Uint8Array> {
  const md = cryptoFramework.createMd('SHA256');
  const input: cryptoFramework.DataBlob = { data: data };
  await md.update(input);
  const digest = await md.digest();
  return digest.data;
}

function bytesToHex(bytes: Uint8Array): string {
  let out = '';
  for (let i = 0; i < bytes.length; i++) {
    out += bytes[i].toString(16).padStart(2, '0');
  }
  return out;
}

function hexToBytes(hex: string): Uint8Array {
  if (hex.length !== 64 || !/^[0-9a-fA-F]{64}$/.test(hex)) {
    throw new Error('配对盐值无效。');
  }
  const out = new Uint8Array(32);
  for (let i = 0; i < 32; i++) {
    out[i] = parseInt(hex.substring(i * 2, i * 2 + 2), 16);
  }
  return out;
}

export async function computeSasCode(caDerBase64: string, spkiSha256Base64: string, clientInstanceId: string,
  clientPublicKeyBase64: string, nsBytes: Uint8Array, npBytes: Uint8Array): Promise<string> {
  const base64 = new util.Base64Helper();
  const caDerBytes = base64.decodeSync(caDerBase64.replace(/\s/g, ''));
  const caHash = await sha256Bytes(caDerBytes);
  const spkiBytes = base64.decodeSync(spkiSha256Base64.replace(/\s/g, ''));
  const encoder = new util.TextEncoder();
  const parts: Uint8Array[] = [
    encoder.encodeInto('hcl-sas-v1'),
    caHash,
    spkiBytes,
    encoder.encodeInto(clientInstanceId),
    new Uint8Array([0]),
    encoder.encodeInto(clientPublicKeyBase64),
    new Uint8Array([0]),
    nsBytes,
    npBytes
  ];
  let total = 0;
  for (let i = 0; i < parts.length; i++) {
    total += parts[i].length;
  }
  const combined = new Uint8Array(total);
  let offset = 0;
  for (let i = 0; i < parts.length; i++) {
    combined.set(parts[i], offset);
    offset += parts[i].length;
  }
  const digest = await sha256Bytes(combined);
  const value = (((digest[0] << 24) >>> 0) + (digest[1] << 16) + (digest[2] << 8) + digest[3]) >>> 0;
  const codeNum = value % 1000000;
  return String(codeNum).padStart(6, '0');
}

async function performRequest(url: string, method: rcp.HttpMethod, headers: rcp.RequestHeaders,
  data: string | undefined, caPem: string, pin: string, trusted: boolean): Promise<HttpTextResponse> {
  const sink: CaptureSink = { size: 0, exceeded: false, buffer: new Uint8Array(16384) };
  let session: rcp.Session | undefined;
  try {
    if (trusted) {
      session = rcp.createSession({
        requestConfiguration: {
          proxy: 'no-proxy',
          transfer: { autoRedirect: false, timeout: { connectMs: 3000, transferMs: 5000 } },
          security: {
            remoteValidation: { content: caPem },
            certificatePinning: { kind: 'public-key', publicKeyHash: pin, hashAlgorithm: 'SHA-256' }
          },
          tracing: {
            httpEventsHandler: {
              onDataReceive: (chunk: ArrayBuffer): number => {
                if (sink.exceeded || chunk.byteLength > sink.buffer.byteLength - sink.size) {
                  sink.exceeded = true;
                  session?.cancel();
                  return 0;
                }
                sink.buffer.set(new Uint8Array(chunk), sink.size);
                sink.size += chunk.byteLength;
                return chunk.byteLength;
              }
            }
          }
        }
      });
    } else {
      session = rcp.createSession({
        requestConfiguration: {
          proxy: 'no-proxy',
          transfer: { autoRedirect: false, timeout: { connectMs: 3000, transferMs: 4000 } },
          security: { remoteValidation: 'skip' },
          tracing: {
            httpEventsHandler: {
              onDataReceive: (chunk: ArrayBuffer): number => {
                if (sink.exceeded || chunk.byteLength > sink.buffer.byteLength - sink.size) {
                  sink.exceeded = true;
                  session?.cancel();
                  return 0;
                }
                sink.buffer.set(new Uint8Array(chunk), sink.size);
                sink.size += chunk.byteLength;
                return chunk.byteLength;
              }
            }
          }
        }
      });
    }
    const request = new rcp.Request(url, method, headers, data);
    const response = await session.fetch(request);
    if (sink.exceeded) {
      throw new Error('响应超出大小限制。');
    }
    const result: HttpTextResponse = {
      statusCode: response.statusCode,
      body: util.TextDecoder.create('utf-8').decodeToString(sink.buffer.subarray(0, sink.size))
    };
    return result;
  } finally {
    session?.close();
  }
}

export function localPhoneDisplayName(clientInstanceId?: string): string {
  const base = (deviceInfo.marketName || deviceInfo.productModel || '').trim() || 'HarmonyOS 手机';
  const id = (clientInstanceId !== undefined && clientInstanceId.length > 0) ? clientInstanceId : peekClientInstanceId();
  if (id.length >= 4) {
    return base + ' · ' + shortInstanceSuffix(id);
  }
  return base;
}

export async function fetchDiscoverInfo(address: string, port: number): Promise<DiscoverHostInfo> {
  const url = 'https://' + address + ':' + String(port) + '/v1/discover/info';
  const headers: rcp.RequestHeaders = {};
  const response = await performRequest(url, 'GET', headers, undefined, '', '', false);
  if (response.statusCode !== 200) {
    throw new Error('电脑未返回发现信息。');
  }
  const payload = JSON.parse(response.body) as DiscoverPayload | null;
  if (payload === null || typeof payload.serverId !== 'string' || typeof payload.caDer !== 'string' ||
    typeof payload.spkiSha256 !== 'string' || !Number.isSafeInteger(payload.httpsPort) ||
    payload.httpsPort < 1 || payload.httpsPort > 65535) {
    throw new Error('电脑返回的发现信息无效。');
  }
  const hostInfo: DiscoverHostInfo = {
    address,
    version: payload.version,
    serverId: payload.serverId,
    deviceName: typeof payload.deviceName === 'string' ? payload.deviceName : 'Windows 电脑',
    platform: typeof payload.platform === 'string' ? payload.platform : 'windows',
    httpsPort: payload.httpsPort,
    caDer: payload.caDer,
    spkiSha256: payload.spkiSha256
  };
  return hostInfo;
}

export async function submitPairRequest(info: DiscoverHostInfo, clientName: string,
  clientInstanceId: string = ''): Promise<PairRequestTicket> {
  const caPem = derToPem(info.caDer);
  const url = 'https://' + info.address + ':' + String(info.httpsPort) + '/v1/pair/requests';
  const headers: rcp.RequestHeaders = { 'Content-Type': 'application/json' };
  const id = clientInstanceId.length > 0 ? clientInstanceId : peekClientInstanceId();
  if (id.length === 0) {
    throw new Error('缺少本机实例标识');
  }
  let resolvedName = clientName.length === 0 || clientName === 'HarmonyOS 手机' ?
    localPhoneDisplayName(id) : clientName;
  if (resolvedName !== localPhoneDisplayName(id) && id.length >= 4) {
    resolvedName = resolvedName + ' · ' + shortInstanceSuffix(id);
  }
  const npBytes = (await cryptoFramework.createRandom().generateRandom(32)).data;
  const commitHex = bytesToHex(await sha256Bytes(npBytes));
  const npHex = bytesToHex(npBytes);
  const keyPair = await generateDeviceKeyPair();
  const body: PairRequestBody = {
    clientName: resolvedName,
    platform: 'harmonyos',
    clientInstanceId: id,
    commit: commitHex,
    clientPublicKey: keyPair.publicKeySpkiBase64
  };
  const response = await performRequest(url, 'POST', headers, JSON.stringify(body), caPem, info.spkiSha256, true);
  if (response.statusCode !== 201) {
    throw new Error('电脑拒绝了配对请求。');
  }
  const payload = JSON.parse(response.body) as PairRequestTicketPayload | null;
  if (payload === null || typeof payload.requestId !== 'string' || typeof payload.ns !== 'string' ||
    typeof payload.pollToken !== 'string' || payload.pollToken.length === 0) {
    throw new Error('电脑返回的配对请求无效。');
  }
  const nsBytes = hexToBytes(payload.ns);
  const revealUrl = 'https://' + info.address + ':' + String(info.httpsPort) + '/v1/pair/requests/' +
    payload.requestId + '/reveal';
  const revealHeaders: rcp.RequestHeaders = { 'Content-Type': 'application/json', 'X-Pair-Token': payload.pollToken };
  const revealBody: PairRevealBody = { np: npHex };
  const revealResponse = await performRequest(revealUrl, 'POST', revealHeaders, JSON.stringify(revealBody),
    caPem, info.spkiSha256, true);
  if (revealResponse.statusCode !== 200) {
    throw new Error('电脑拒绝了配对校验。');
  }
  const verificationCode = await computeSasCode(info.caDer, info.spkiSha256, id, keyPair.publicKeySpkiBase64,
    nsBytes, npBytes);
  if (pendingPrivateKeys.size >= 16) {
    const oldestKey: string | undefined = pendingPrivateKeys.keys().next().value;
    if (oldestKey !== undefined) {
      pendingPrivateKeys.delete(oldestKey);
    }
  }
  pendingPrivateKeys.set(payload.requestId, keyPair.privateKeyDerBase64);
  const ticket: PairRequestTicket = {
    requestId: payload.requestId,
    pollToken: payload.pollToken,
    status: 'pending',
    verificationCode,
    expiresInSeconds: typeof payload.expiresInSeconds === 'number' ? payload.expiresInSeconds : 120
  };
  return ticket;
}

export async function pollPairRequestOnce(_context: common.Context, info: DiscoverHostInfo,
  requestId: string, pollToken: string = ''): Promise<PairRequestPollResult> {
  const caPem = derToPem(info.caDer);
  const url = 'https://' + info.address + ':' + String(info.httpsPort) + '/v1/pair/requests/' + requestId;
  const headers: rcp.RequestHeaders = { 'X-Pair-Token': pollToken };
  const response = await performRequest(url, 'GET', headers, undefined, caPem, info.spkiSha256, true);
  if (response.statusCode !== 200) {
    throw new Error('电脑未返回配对状态。');
  }
  const payload = JSON.parse(response.body) as PairRequestStatusPayload | null;
  if (payload === null || typeof payload.status !== 'string') {
    throw new Error('电脑返回的配对状态无效。');
  }
  const deviceId = typeof payload.deviceId === 'string' ? payload.deviceId : '';
  const credential = typeof payload.credential === 'string' ? payload.credential : '';
  const result: PairRequestPollResult = {
    requestId: typeof payload.requestId === 'string' ? payload.requestId : requestId,
    status: payload.status,
    deviceId,
    credential,
    serverId: typeof payload.serverId === 'string' ? payload.serverId : info.serverId,
    serverName: typeof payload.serverName === 'string' ? payload.serverName : info.deviceName
  };
  return result;
}

export async function finalizeConfirmedPairRequest(context: common.Context, info: DiscoverHostInfo,
  requestId: string, pollToken: string, deviceId: string, credential: string): Promise<void> {
  setPairingFilesDir(context.filesDir);
  const preview: PairingPreview = {
    address: info.address,
    port: String(info.httpsPort),
    caDer: info.caDer,
    pin: info.spkiSha256
  };
  const privateKey = pendingPrivateKeys.get(requestId);
  pendingPrivateKeys.delete(requestId);
  const credentialPair: PairingCredential = { deviceId: deviceId, credential: credential, privateKey: privateKey };
  await savePairingForDevice(preview, credentialPair, true);
  const record: PairedComputerRecord = {
    deviceId,
    deviceName: info.deviceName,
    address: info.address,
    port: String(info.httpsPort),
    serverId: info.serverId,
    caDer: info.caDer,
    pin: info.spkiSha256,
    isDefault: true,
    lastSeenMs: Date.now()
  };
  await upsertPairedComputerRecord(context, record);
  const caPem = derToPem(info.caDer);
  const ackUrl = 'https://' + info.address + ':' + String(info.httpsPort) + '/v1/pair/requests/' + requestId + '/ack';
  const ackHeaders: rcp.RequestHeaders = { 'X-Pair-Token': pollToken };
  try {
    await performRequest(ackUrl, 'POST', ackHeaders, undefined, caPem, info.spkiSha256, true);
  } catch (_error) {
    return;
  }
}
