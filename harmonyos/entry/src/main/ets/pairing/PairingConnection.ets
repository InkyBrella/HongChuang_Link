import { util } from '@kit.ArkTS';
import { BusinessError } from '@kit.BasicServicesKit';
import { http } from '@kit.NetworkKit';
import { rcp } from '@kit.RemoteCommunicationKit';
import { PairingInvitation, PairingPreview } from './PairingCode';
import { StoredPairing } from './PairingAsset';
import { AuthUnauthorizedError, generateDeviceKeyPair, getValidSessionToken } from './DeviceKeyAuth';

interface PairingRequest {
  token: string;
  clientName?: string;
  clientInstanceId?: string;
  clientPublicKey?: string;
}

export interface PairedResponse {
  responseCode: number;
  result: string | ArrayBuffer;
}

export interface RedeemedPairingResult {
  response: PairedResponse;
  privateKey: string;
}

export interface QrRedemptionPending {
  redemptionId: string;
  pollToken: string;
  deviceId: string;
  expiresInSeconds: number;
}

export interface QrRedemptionPollPayload {
  status: string;
  deviceId?: string;
  credential?: string | null;
}

interface QrRedemptionPendingPayload {
  status?: string;
  redemptionId?: string;
  pollToken?: string;
  deviceId?: string;
  expiresInSeconds?: number;
}

export function windowsConnectionMessage(code: number, https: boolean): string {
  switch (code) {
    case 2300007:
      return '无法连接 Windows。请检查服务是否启动，以及地址、端口和网络。';
    case 2300028:
      return '连接超时。请检查两端 Wi-Fi、Windows 防火墙和热点隔离。';
    case 2300047:
      return 'Windows 返回了重定向。请核对直接连接的地址和端口。';
    case 2300058:
    case 2300059:
    case 2300060:
    case 2300077:
      return 'HTTPS 身份校验失败。请核对 Windows 地址、CA 和公钥 PIN，或重新配对。';
    default:
      return https ? 'HTTPS 请求中断。请检查 Windows 服务、网络和配对信息。'
        : '请求中断。请检查 Windows 服务、地址和网络。';
  }
}

export function lanRequestOptions(method: http.RequestMethod): http.HttpRequestOptions {
  return {
    method: method,
    expectDataType: http.HttpDataType.STRING,
    usingCache: false,
    usingProxy: false,
    connectTimeout: 4000,
    readTimeout: 4000,
    maxLimit: 1024,
    maxRedirects: 0
  };
}

export function applyHttpsTrust(options: http.HttpRequestOptions, ca: string, pin: string): void {
  const lines = ca.match(/.{1,64}/g) ?? [];
  options.caData = `-----BEGIN CERTIFICATE-----\n${lines.join('\n')}\n-----END CERTIFICATE-----\n`;
  options.certificatePinning = { publicKeyHash: pin, hashAlgorithm: 'SHA-256' };
}

export async function redeemPairing(invitation: PairingInvitation, clientInstanceId?: string,
  clientName?: string): Promise<PairedResponse> {
  const body: PairingRequest = { token: invitation.token };
  if (clientInstanceId !== undefined && clientInstanceId.length > 0) {
    body.clientInstanceId = clientInstanceId;
  }
  if (clientName !== undefined && clientName.length > 0) {
    body.clientName = clientName;
  }
  return await secureRequest(invitation, 'POST', '/v1/pair', { 'Content-Type': 'application/json' },
    JSON.stringify(body), 4000, 0);
}

export async function redeemPairingWithKey(invitation: PairingInvitation, clientInstanceId?: string,
  clientName?: string): Promise<RedeemedPairingResult> {
  const keyPair = await generateDeviceKeyPair();
  const body: PairingRequest = {
    token: invitation.token,
    clientPublicKey: keyPair.publicKeySpkiBase64
  };
  if (clientInstanceId !== undefined && clientInstanceId.length > 0) {
    body.clientInstanceId = clientInstanceId;
  }
  if (clientName !== undefined && clientName.length > 0) {
    body.clientName = clientName;
  }
  const response = await secureRequest(invitation, 'POST', '/v1/pair', { 'Content-Type': 'application/json' },
    JSON.stringify(body), 4000, 0);
  return { response: response, privateKey: keyPair.privateKeyDerBase64 };
}

export function parseQrRedemptionPending(content: string): QrRedemptionPending | undefined {
  let payload: QrRedemptionPendingPayload | null = null;
  try {
    payload = JSON.parse(content) as QrRedemptionPendingPayload | null;
  } catch (_) {
    return undefined;
  }
  if (payload === null || payload.status !== 'pending' ||
    typeof payload.redemptionId !== 'string' || payload.redemptionId.length === 0 ||
    typeof payload.pollToken !== 'string' || payload.pollToken.length === 0 ||
    typeof payload.deviceId !== 'string' || payload.deviceId.length === 0) {
    return undefined;
  }
  return {
    redemptionId: payload.redemptionId,
    pollToken: payload.pollToken,
    deviceId: payload.deviceId,
    expiresInSeconds: typeof payload.expiresInSeconds === 'number' ? payload.expiresInSeconds : 60
  };
}

export async function pollQrRedemption(invitation: PairingPreview, redemptionId: string,
  pollToken: string): Promise<PairedResponse> {
  return await secureRequest(invitation, 'GET', '/v1/pair/redemptions/' + encodeURIComponent(redemptionId),
    { 'X-Pair-Token': pollToken }, undefined, 4000, 0);
}

export async function pairedTransferRequest(pairing: StoredPairing, method: http.RequestMethod, path: string,
  data?: string | ArrayBuffer, readTimeout: number = 15000, binaryLimit: number = 0): Promise<PairedResponse> {
  let token = '';
  try {
    token = await getValidSessionToken(pairing, false);
  } catch (error) {
    if (error instanceof AuthUnauthorizedError) {
      return { responseCode: 401, result: '{"code":"unauthorized"}' };
    }
    throw (error instanceof Error ? error : new Error('HTTPS 请求中断。请检查 Windows 服务、网络和配对信息。'));
  }
  const buildHeaders = (bearer: string): rcp.RequestHeaders => {
    const headers: rcp.RequestHeaders = { 'Authorization': 'Bearer ' + bearer };
    if (data !== undefined) {
      headers['Content-Type'] = typeof data === 'string' ? 'application/json' : 'application/octet-stream';
    }
    return headers;
  };
  let response = await secureRequest(pairing, method, path, buildHeaders(token), data, readTimeout, binaryLimit);
  if (response.responseCode === 401 && pairing.privateKey !== undefined && pairing.privateKey.length > 0) {
    let refreshedToken = '';
    try {
      refreshedToken = await getValidSessionToken(pairing, true);
    } catch (error) {
      if (error instanceof AuthUnauthorizedError) {
        return { responseCode: 401, result: '{"code":"unauthorized"}' };
      }
      throw (error instanceof Error ? error : new Error('HTTPS 请求中断。请检查 Windows 服务、网络和配对信息。'));
    }
    response = await secureRequest(pairing, method, path, buildHeaders(refreshedToken), data, readTimeout,
      binaryLimit);
  }
  return response;
}

interface PooledRcpSession {
  key: string;
  session: rcp.Session;
  lastUsedMs: number;
}

const maxPooledSessions = 4;
const sessionPool: Map<string, PooledRcpSession> = new Map<string, PooledRcpSession>();

function sessionPoolKey(pairing: PairingPreview): string {
  return pairing.address + ':' + pairing.port + '|' + pairing.pin + '|' + pairing.caDer;
}

export function closeAllPooledSessions(): void {
  sessionPool.forEach((entry: PooledRcpSession) => {
    entry.session.close();
  });
  sessionPool.clear();
}

function getOrCreatePooledSession(pairing: PairingPreview, caPem: string): rcp.Session {
  const key = sessionPoolKey(pairing);
  const existing = sessionPool.get(key);
  if (existing !== undefined) {
    existing.lastUsedMs = Date.now();
    return existing.session;
  }
  if (sessionPool.size >= maxPooledSessions) {
    let evictKey = '';
    let oldestMs = Number.MAX_SAFE_INTEGER;
    sessionPool.forEach((entry: PooledRcpSession, entryKey: string) => {
      if (entry.lastUsedMs < oldestMs) {
        oldestMs = entry.lastUsedMs;
        evictKey = entryKey;
      }
    });
    if (evictKey.length > 0) {
      const evicted = sessionPool.get(evictKey);
      if (evicted !== undefined) {
        sessionPool.delete(evictKey);
        evicted.session.close();
      }
    }
  }
  const session = rcp.createSession({
    requestConfiguration: {
      proxy: 'no-proxy',
      transfer: { autoRedirect: false, timeout: { connectMs: 4000, transferMs: 15000 } },
      security: {
        remoteValidation: { content: caPem },
        certificatePinning: { kind: 'public-key', publicKeyHash: pairing.pin, hashAlgorithm: 'SHA-256' }
      }
    }
  });
  sessionPool.set(key, { key: key, session: session, lastUsedMs: Date.now() });
  return session;
}

function evictPooledSession(pairing: PairingPreview): void {
  const key = sessionPoolKey(pairing);
  const entry = sessionPool.get(key);
  if (entry !== undefined) {
    sessionPool.delete(key);
    entry.session.close();
  }
}

async function secureRequest(pairing: PairingPreview, method: rcp.HttpMethod, path: string,
  headers: rcp.RequestHeaders, data: string | ArrayBuffer | undefined, timeout: number,
  binaryLimit: number): Promise<PairedResponse> {
  const lines = pairing.caDer.match(/.{1,64}/g) ?? [];
  const caPem = `-----BEGIN CERTIFICATE-----\n${lines.join('\n')}\n-----END CERTIFICATE-----\n`;
  const buffer = new Uint8Array(binaryLimit > 0 ? binaryLimit : 262144);
  let size = 0;
  let limitExceeded = false;
  // Reuse the pooled TLS 1.3 connection keyed by the full trust identity.
  const session = getOrCreatePooledSession(pairing, caPem);
  try {
    const request = new rcp.Request(`https://${pairing.address}:${pairing.port}${path}`, method, headers, data);
    const requestConfiguration: rcp.Configuration = {
      proxy: 'no-proxy',
      transfer: { autoRedirect: false, timeout: { connectMs: 4000, transferMs: timeout } },
      security: {
        remoteValidation: { content: caPem },
        certificatePinning: { kind: 'public-key', publicKeyHash: pairing.pin, hashAlgorithm: 'SHA-256' }
      },
      tracing: {
        httpEventsHandler: {
          onDataReceive: (chunk: ArrayBuffer): number => {
            if (limitExceeded || chunk.byteLength > buffer.byteLength - size) {
              limitExceeded = true;
              session.cancel(request);
              return 0;
            }
            buffer.set(new Uint8Array(chunk), size);
            size += chunk.byteLength;
            return chunk.byteLength;
          }
        }
      }
    };
    request.configuration = requestConfiguration;
    const response = await session.fetch(request);
    if (limitExceeded) {
      throw new Error('Response limit exceeded');
    }
    return {
      responseCode: response.statusCode,
      result: binaryLimit > 0 ? buffer.buffer.slice(0, size) :
        util.TextDecoder.create('utf-8').decodeToString(buffer.subarray(0, size))
    };
  } catch (error) {
    if (limitExceeded) {
      throw new Error('Windows 返回的响应超出大小限制。');
    }
    evictPooledSession(pairing);
    const code = (error as BusinessError).code;
    if (code === 1007900035 || code === 1007900090) {
      throw new Error(windowsConnectionMessage(2300060, true));
    }
    throw new Error(windowsConnectionMessage(code >= 1007900000 && code < 1007900100 ?
      2300000 + (code - 1007900000) : 0, true));
  }
}
