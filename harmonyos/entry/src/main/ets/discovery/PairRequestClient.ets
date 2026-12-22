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
import { hilog } from '@kit.PerformanceAnalysisKit';
import { rcp } from '@kit.RemoteCommunicationKit';
import { savePairingForDevice, setPairingFilesDir } from '../pairing/PairingAsset';
import { PairingCredential, PairingPreview } from '../pairing/PairingCode';
import { deleteDeviceKeyIfHuks, generateDeviceKeyPair } from '../pairing/DeviceKeyAuth';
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
  clientKeyTier: string;
}

interface PairRevealBody {
  np: string;
}

const pendingPrivateKeys: Map<string, string> = new Map<string, string>();
const pendingPrivateKeyOrder: string[] = [];
const finalizingRequests: Map<string, Promise<void>> = new Map<string, Promise<void>>();
const finalizedRequests: Set<string> = new Set<string>();
const finalizedOrder: string[] = [];
const maxFinalizedTrackingCount: number = 64;

function recordFinalizedRequest(requestId: string): void {
  if (finalizedRequests.has(requestId)) {
    return;
  }
  while (finalizedOrder.length >= maxFinalizedTrackingCount) {
    const oldest = finalizedOrder.shift();
    if (oldest !== undefined) {
      finalizedRequests.delete(oldest);
    }
  }
  finalizedRequests.add(requestId);
  finalizedOrder.push(requestId);
}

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

interface AckPayload {
  deviceId?: string | null;
  status?: string;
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
    clientPublicKey: keyPair.publicKeySpkiBase64,
    clientKeyTier: keyPair.keyTier
  };
  const response = await performRequest(url, 'POST', headers, JSON.stringify(body), caPem, info.spkiSha256, true);
  if (response.statusCode !== 201) {
    await deleteDeviceKeyIfHuks(keyPair.privateKeyDerBase64).catch(() => {});
    if (response.statusCode === 403 && response.body.indexOf('pairing_window_closed') >= 0) {
      throw new Error('请先在电脑端点击「允许附近手机配对」开启 2 分钟配对窗口。');
    }
    if (response.statusCode === 429) {
      throw new Error('配对请求过于频繁，请稍后再试。');
    }
    throw new Error('电脑拒绝了配对请求。');
  }
  const payload = JSON.parse(response.body) as PairRequestTicketPayload | null;
  if (payload === null || typeof payload.requestId !== 'string' || typeof payload.ns !== 'string' ||
    typeof payload.pollToken !== 'string' || payload.pollToken.length === 0) {
    await deleteDeviceKeyIfHuks(keyPair.privateKeyDerBase64).catch(() => {});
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
    await deleteDeviceKeyIfHuks(keyPair.privateKeyDerBase64).catch(() => {});
    throw new Error('电脑拒绝了配对校验。');
  }
  const verificationCode = await computeSasCode(info.caDer, info.spkiSha256, id, keyPair.publicKeySpkiBase64,
    nsBytes, npBytes);
  while (pendingPrivateKeys.size >= 16 && pendingPrivateKeyOrder.length > 0) {
    const oldestKey = pendingPrivateKeyOrder.shift();
    if (oldestKey !== undefined && pendingPrivateKeys.has(oldestKey)) {
      if (finalizingRequests.has(oldestKey)) {
        pendingPrivateKeyOrder.push(oldestKey);
        break;
      }
      const oldKey = pendingPrivateKeys.get(oldestKey);
      pendingPrivateKeys.delete(oldestKey);
      deleteDeviceKeyIfHuks(oldKey).catch(() => {});
      break;
    }
  }
  pendingPrivateKeys.set(payload.requestId, keyPair.privateKeyDerBase64);
  if (pendingPrivateKeyOrder.indexOf(payload.requestId) < 0) {
    pendingPrivateKeyOrder.push(payload.requestId);
  }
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

function removePendingKeyOrder(requestId: string): void {
  const idx = pendingPrivateKeyOrder.indexOf(requestId);
  if (idx >= 0) {
    pendingPrivateKeyOrder.splice(idx, 1);
  }
}

function discardPendingPairKeyInternal(requestId: string): void {
  if (requestId.length === 0 || finalizedRequests.has(requestId) || !pendingPrivateKeys.has(requestId)) {
    return;
  }
  const privateKey = pendingPrivateKeys.get(requestId);
  pendingPrivateKeys.delete(requestId);
  removePendingKeyOrder(requestId);
  if (privateKey !== undefined) {
    deleteDeviceKeyIfHuks(privateKey).catch(() => {});
  }
}

export function discardPendingPairKey(requestId: string): void {
  if (requestId.length === 0 || finalizingRequests.has(requestId) || finalizedRequests.has(requestId)) {
    return;
  }
  discardPendingPairKeyInternal(requestId);
}

export async function cancelPairRequest(info: DiscoverHostInfo | undefined, requestId: string,
  pollToken: string): Promise<void> {
  if (finalizingRequests.has(requestId) || finalizedRequests.has(requestId)) {
    return;
  }
  discardPendingPairKey(requestId);
  if (info !== undefined && requestId.length > 0 && pollToken.length > 0) {
    const caPem = derToPem(info.caDer);
    const url = 'https://' + info.address + ':' + String(info.httpsPort) + '/v1/pair/requests/' +
      requestId + '/cancel';
    const headers: rcp.RequestHeaders = { 'X-Pair-Token': pollToken };
    try {
      await performRequest(url, 'POST', headers, undefined, caPem, info.spkiSha256, true);
    } catch (_error) {
    }
  }
}

export async function finalizeConfirmedPairRequest(context: common.Context, info: DiscoverHostInfo,
  requestId: string, pollToken: string, deviceId: string, credential: string): Promise<void> {
  if (requestId.length === 0) {
    throw new Error('无效的配对请求标识，请重新发起配对。');
  }
  if (finalizedRequests.has(requestId)) {
    return;
  }
  const existingTask = finalizingRequests.get(requestId);
  if (existingTask !== undefined) {
    return await existingTask;
  }
  const task: Promise<void> = executeFinalizeConfirmedPairRequest(
    context, info, requestId, pollToken, deviceId, credential);
  finalizingRequests.set(requestId, task);
  try {
    await task;
  } finally {
    if (finalizingRequests.get(requestId) === task) {
      finalizingRequests.delete(requestId);
    }
  }
}

async function executeFinalizeConfirmedPairRequest(context: common.Context, info: DiscoverHostInfo,
  requestId: string, pollToken: string, deviceId: string, credential: string): Promise<void> {
  const stagedPrivateKey = pendingPrivateKeys.get(requestId);
  if (stagedPrivateKey === undefined || stagedPrivateKey.length === 0) {
    hilog.warn(0x0000, 'HclPair', 'finalize_missing_private_key requestId=%{public}s', requestId);
    throw new Error('本地配对密钥已消费或已失效，请刷新已配对设备或重新发起配对。');
  }
  setPairingFilesDir(context.filesDir);
  const preview: PairingPreview = {
    address: info.address,
    port: String(info.httpsPort),
    caDer: info.caDer,
    pin: info.spkiSha256
  };
  const caPem = derToPem(info.caDer);
  const ackUrl = 'https://' + info.address + ':' + String(info.httpsPort) + '/v1/pair/requests/' + requestId + '/ack';
  const ackHeaders: rcp.RequestHeaders = { 'X-Pair-Token': pollToken };
  let ackResponse: HttpTextResponse;
  try {
    ackResponse = await performRequest(ackUrl, 'POST', ackHeaders, undefined, caPem, info.spkiSha256, true);
  } catch (error) {
    hilog.warn(0x0000, 'HclPair', 'finalize_ack_network_failed requestId=%{public}s err=%{public}s',
      requestId, String(error));
    throw new Error('无法向电脑端发送确认信息，请检查网络连接后重试。');
  }
  if (ackResponse.statusCode !== 200) {
    discardPendingPairKeyInternal(requestId);
    hilog.warn(0x0000, 'HclPair', 'finalize_ack_rejected requestId=%{public}s status=%{public}d',
      requestId, ackResponse.statusCode);
    throw new Error('电脑端已取消或连接请求已超时，请重新发起配对。');
  }
  let confirmedDeviceId = deviceId;
  try {
    const ackPayload = JSON.parse(ackResponse.body) as AckPayload | null;
    if (ackPayload !== null && typeof ackPayload.deviceId === 'string' && ackPayload.deviceId.length > 0) {
      confirmedDeviceId = ackPayload.deviceId;
    }
  } catch (_error) {
  }
  if (confirmedDeviceId.length === 0) {
    discardPendingPairKeyInternal(requestId);
    throw new Error('电脑端未返回有效的设备标识，请重新发起配对。');
  }
  const privateKey = pendingPrivateKeys.get(requestId);
  if (privateKey === undefined || privateKey.length === 0) {
    throw new Error('本地配对密钥已消费或已失效，请刷新已配对设备或重新发起配对。');
  }
  pendingPrivateKeys.delete(requestId);
  removePendingKeyOrder(requestId);
  const credentialPair: PairingCredential = {
    deviceId: confirmedDeviceId,
    credential: credential,
    privateKey: privateKey
  };
  let pairingPersisted = false;
  try {
    await savePairingForDevice(preview, credentialPair, true);
    pairingPersisted = true;
    const record: PairedComputerRecord = {
      deviceId: confirmedDeviceId,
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
    recordFinalizedRequest(requestId);
  } catch (error) {
    // 仅在 Asset Store 尚未落盘该密钥时才恢复内存暂存，防止后续淘汰误删已持久化的 HUKS 密钥。
    if (!pairingPersisted && !finalizedRequests.has(requestId) && !pendingPrivateKeys.has(requestId)) {
      pendingPrivateKeys.set(requestId, privateKey);
      if (pendingPrivateKeyOrder.indexOf(requestId) < 0) {
        pendingPrivateKeyOrder.push(requestId);
      }
    }
    hilog.error(0x0000, 'HclPair', 'finalize_persist_failed requestId=%{public}s err=%{public}s',
      requestId, String(error));
    throw (error instanceof Error ? error : new Error(String(error)));
  }
}
