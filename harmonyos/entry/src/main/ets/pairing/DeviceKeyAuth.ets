// Asymmetric ECDSA P-256 challenge-response authentication and single-use WebSocket ticket helper.
import { util } from '@kit.ArkTS';
import { cryptoFramework } from '@kit.CryptoArchitectureKit';
import { rcp } from '@kit.RemoteCommunicationKit';
import { PairingPreview } from './PairingCode';
import { StoredPairing } from './PairingAsset';

export interface GeneratedDeviceKeyPair {
  publicKeySpkiBase64: string;
  privateKeyDerBase64: string;
}

export interface WsTicketGrant {
  wsTicket: string;
  clientNonce: Uint8Array;
  serverNonce: Uint8Array;
}

export class AuthUnauthorizedError extends Error {
  constructor(message: string) {
    super(message);
  }
}

interface CachedSession {
  sessionToken: string;
  expiresAt: number;
}

interface ChallengeRequestBody {
  deviceId: string;
  clientNonce: string;
}

interface ChallengeResponsePayload {
  challengeId: string;
  serverNonce: string;
  serverPublicKey: string;
  serverSignature: string;
}

interface SessionRequestBody {
  challengeId: string;
  deviceId: string;
  signature: string;
}

interface SessionResponsePayload {
  sessionToken: string;
  expiresInSeconds: number;
  wsTicket: string;
}

interface WsTicketRequestBody {
  clientNonce: string;
}

interface WsTicketResponsePayload {
  wsTicket: string;
  serverNonce: string;
}

interface PostJsonResult {
  statusCode: number;
  body: string;
}

interface SessionExchangeResult {
  sessionToken: string;
  wsTicket: string;
  clientNonce: Uint8Array;
  serverNonce: Uint8Array;
  expiresInSeconds: number;
}

const maxSinkBytes = 8192;
const sessionCache: Map<string, CachedSession> = new Map<string, CachedSession>();

function utf8(text: string): Uint8Array {
  return new util.TextEncoder().encodeInto(text);
}

function concatParts(parts: Uint8Array[]): Uint8Array {
  let total = 0;
  for (let i = 0; i < parts.length; i++) {
    total += parts[i].length;
  }
  const result = new Uint8Array(total);
  let offset = 0;
  for (let i = 0; i < parts.length; i++) {
    result.set(parts[i], offset);
    offset += parts[i].length;
  }
  return result;
}

function bytesToHex(bytes: Uint8Array): string {
  let hex = '';
  for (let i = 0; i < bytes.length; i++) {
    const value = bytes[i];
    hex += value < 16 ? '0' + value.toString(16) : value.toString(16);
  }
  return hex;
}

function isHex32(value: string): boolean {
  return value.length === 64 && /^[0-9a-fA-F]{64}$/.test(value);
}

function hexToBytes(hex: string): Uint8Array {
  const result = new Uint8Array(hex.length / 2);
  for (let i = 0; i < result.length; i++) {
    const high = parseInt(hex.substring(i * 2, i * 2 + 1), 16);
    const low = parseInt(hex.substring(i * 2 + 1, i * 2 + 2), 16);
    result[i] = high * 16 + low;
  }
  return result;
}

function randomBytes(length: number): Uint8Array {
  const blob: cryptoFramework.DataBlob = cryptoFramework.createRandom().generateRandomSync(length);
  const result = new Uint8Array(length);
  result.set(blob.data.subarray(0, Math.min(length, blob.data.length)));
  return result;
}

function caDerToPem(caDerBase64: string): string {
  let body = '';
  for (let i = 0; i < caDerBase64.length; i += 64) {
    body += caDerBase64.substring(i, i + 64) + '\n';
  }
  return '-----BEGIN CERTIFICATE-----\n' + body + '-----END CERTIFICATE-----\n';
}

function buildServerAuthTranscript(deviceId: string, clientNonce: Uint8Array,
  serverNonce: Uint8Array): Uint8Array {
  const parts: Uint8Array[] = [
    utf8('hcl-srv-auth-v1'),
    new Uint8Array([0]),
    utf8(deviceId),
    new Uint8Array([0]),
    clientNonce,
    serverNonce
  ];
  return concatParts(parts);
}

function buildClientAuthTranscript(deviceId: string, clientNonce: Uint8Array, serverNonce: Uint8Array,
  serverPinBytes: Uint8Array): Uint8Array {
  const parts: Uint8Array[] = [
    utf8('hcl-cli-auth-v1'),
    new Uint8Array([0]),
    utf8(deviceId),
    new Uint8Array([0]),
    clientNonce,
    serverNonce,
    serverPinBytes
  ];
  return concatParts(parts);
}

function buildWsHelloTranscript(deviceId: string, clientNonce: Uint8Array,
  serverNonce: Uint8Array): Uint8Array {
  const parts: Uint8Array[] = [
    utf8('hcl-ws-hello-v1'),
    new Uint8Array([0]),
    utf8(deviceId),
    new Uint8Array([0]),
    clientNonce,
    serverNonce
  ];
  return concatParts(parts);
}

function sessionCacheKey(deviceId: string, pairing: PairingPreview): string {
  return deviceId + '|' + pairing.address + ':' + pairing.port + '|' + pairing.pin;
}

function parseChallengePayload(text: string): ChallengeResponsePayload | undefined {
  try {
    const payload = JSON.parse(text) as ChallengeResponsePayload | null;
    if (payload === null || typeof payload.challengeId !== 'string' || payload.challengeId.length === 0 ||
      typeof payload.serverNonce !== 'string' || !isHex32(payload.serverNonce) ||
      typeof payload.serverPublicKey !== 'string' || payload.serverPublicKey.length === 0 ||
      typeof payload.serverSignature !== 'string' || payload.serverSignature.length === 0) {
      return undefined;
    }
    return payload;
  } catch (_) {
    return undefined;
  }
}

function parseSessionPayload(text: string): SessionResponsePayload | undefined {
  try {
    const payload = JSON.parse(text) as SessionResponsePayload | null;
    if (payload === null || typeof payload.sessionToken !== 'string' || payload.sessionToken.length === 0 ||
      typeof payload.wsTicket !== 'string' || payload.wsTicket.length === 0 ||
      typeof payload.expiresInSeconds !== 'number' || payload.expiresInSeconds <= 0 ||
      payload.expiresInSeconds > 1000000000) {
      return undefined;
    }
    return payload;
  } catch (_) {
    return undefined;
  }
}

function parseWsTicketPayload(text: string): WsTicketResponsePayload | undefined {
  try {
    const payload = JSON.parse(text) as WsTicketResponsePayload | null;
    if (payload === null || typeof payload.wsTicket !== 'string' || payload.wsTicket.length === 0 ||
      typeof payload.serverNonce !== 'string' || !isHex32(payload.serverNonce)) {
      return undefined;
    }
    return payload;
  } catch (_) {
    return undefined;
  }
}

export async function generateDeviceKeyPair(): Promise<GeneratedDeviceKeyPair> {
  const generator = cryptoFramework.createAsyKeyGenerator('ECC256');
  const keyPair = await generator.generateKeyPair();
  const helper = new util.Base64Helper();
  return {
    publicKeySpkiBase64: helper.encodeToStringSync(keyPair.pubKey.getEncoded().data),
    privateKeyDerBase64: helper.encodeToStringSync(keyPair.priKey.getEncoded().data)
  };
}

export async function verifyServerPinnedSignature(expectedPinBase64: string, serverPublicKeyBase64: string,
  transcript: Uint8Array, signatureBase64: string): Promise<boolean> {
  const helper = new util.Base64Helper();
  let spkiBytes: Uint8Array;
  let signatureBytes: Uint8Array;
  try {
    spkiBytes = helper.decodeSync(serverPublicKeyBase64);
    signatureBytes = helper.decodeSync(signatureBase64);
  } catch (_) {
    return false;
  }
  try {
    const md = cryptoFramework.createMd('SHA256');
    const pinInput: cryptoFramework.DataBlob = { data: spkiBytes };
    await md.update(pinInput);
    const digest = await md.digest();
    if (helper.encodeToStringSync(digest.data) !== expectedPinBase64) {
      return false;
    }
    const generator = cryptoFramework.createAsyKeyGenerator('ECC256');
    const pubBlob: cryptoFramework.DataBlob = { data: spkiBytes };
    const keyPair = await generator.convertKey(pubBlob, null);
    const verifier = cryptoFramework.createVerify('ECC256|SHA256');
    await verifier.init(keyPair.pubKey);
    const msgBlob: cryptoFramework.DataBlob = { data: transcript };
    const sigBlob: cryptoFramework.DataBlob = { data: signatureBytes };
    return await verifier.verify(msgBlob, sigBlob);
  } catch (_) {
    return false;
  }
}

export async function signWithDevicePrivateKey(privateKeyBase64: string,
  transcript: Uint8Array): Promise<string> {
  const helper = new util.Base64Helper();
  const generator = cryptoFramework.createAsyKeyGenerator('ECC256');
  const priBlob: cryptoFramework.DataBlob = { data: helper.decodeSync(privateKeyBase64) };
  const keyPair = await generator.convertKey(null, priBlob);
  const signer = cryptoFramework.createSign('ECC256|SHA256');
  await signer.init(keyPair.priKey);
  const msgBlob: cryptoFramework.DataBlob = { data: transcript };
  const signature = await signer.sign(msgBlob);
  return helper.encodeToStringSync(signature.data);
}

async function postPinnedJson(pairing: PairingPreview, path: string, jsonBody: string,
  authBearer: string = ''): Promise<PostJsonResult> {
  const url = 'https://' + pairing.address + ':' + pairing.port + path;
  const caPem = caDerToPem(pairing.caDer);
  const headers: rcp.RequestHeaders = {
    'Content-Type': 'application/json',
    'Accept': 'application/json'
  };
  if (authBearer.length > 0) {
    headers['Authorization'] = 'Bearer ' + authBearer;
  }
  const buffer = new Uint8Array(maxSinkBytes);
  let size = 0;
  let limitExceeded = false;
  let session: rcp.Session | undefined = undefined;
  try {
    session = rcp.createSession({
      requestConfiguration: {
        proxy: 'no-proxy',
        transfer: { autoRedirect: false, timeout: { connectMs: 4000, transferMs: 6000 } },
        security: {
          remoteValidation: { content: caPem },
          certificatePinning: {
            kind: 'public-key',
            publicKeyHash: pairing.pin,
            hashAlgorithm: 'SHA-256'
          }
        },
        tracing: {
          httpEventsHandler: {
            onDataReceive: (chunk: ArrayBuffer): number => {
              if (limitExceeded || chunk.byteLength > buffer.byteLength - size) {
                limitExceeded = true;
                session?.cancel();
                return 0;
              }
              buffer.set(new Uint8Array(chunk), size);
              size += chunk.byteLength;
              return chunk.byteLength;
            }
          }
        }
      }
    });
    const request = new rcp.Request(url, 'POST', headers, jsonBody);
    const response = await session.fetch(request);
    if (limitExceeded) {
      throw new Error('响应超出大小限制。');
    }
    const bodyText = util.TextDecoder.create('utf-8').decodeToString(buffer.subarray(0, size));
    return { statusCode: response.statusCode, body: bodyText };
  } finally {
    session?.close();
  }
}

async function exchangeChallenge(pairing: StoredPairing): Promise<SessionExchangeResult> {
  const privateKey = pairing.privateKey;
  if (privateKey === undefined || privateKey.length === 0) {
    throw new AuthUnauthorizedError('设备凭证已失效，请重新配对。');
  }
  const clientNonce = randomBytes(32);
  const challengeBody: ChallengeRequestBody = {
    deviceId: pairing.deviceId,
    clientNonce: bytesToHex(clientNonce)
  };
  const challengeResponse = await postPinnedJson(pairing, '/v1/auth/challenge', JSON.stringify(challengeBody));
  if (challengeResponse.statusCode === 401 || challengeResponse.statusCode === 403) {
    throw new AuthUnauthorizedError('设备凭证已失效，请重新配对。');
  }
  if (challengeResponse.statusCode !== 200) {
    throw new Error('认证挑战请求失败。');
  }
  const challenge = parseChallengePayload(challengeResponse.body);
  if (challenge === undefined) {
    throw new Error('认证挑战响应无效。');
  }
  const serverNonce = hexToBytes(challenge.serverNonce);
  const serverTranscript = buildServerAuthTranscript(pairing.deviceId, clientNonce, serverNonce);
  const serverVerified = await verifyServerPinnedSignature(pairing.pin, challenge.serverPublicKey,
    serverTranscript, challenge.serverSignature);
  if (!serverVerified) {
    throw new Error('HTTPS 身份校验失败。请核对 Windows 地址、CA 和公钥 PIN，或重新配对。');
  }
  const helper = new util.Base64Helper();
  const serverPinBytes = helper.decodeSync(pairing.pin);
  const clientTranscript = buildClientAuthTranscript(pairing.deviceId, clientNonce, serverNonce,
    serverPinBytes);
  const signature = await signWithDevicePrivateKey(privateKey, clientTranscript);
  const sessionBody: SessionRequestBody = {
    challengeId: challenge.challengeId,
    deviceId: pairing.deviceId,
    signature: signature
  };
  const sessionResponse = await postPinnedJson(pairing, '/v1/auth/session', JSON.stringify(sessionBody));
  if (sessionResponse.statusCode === 401 || sessionResponse.statusCode === 403) {
    throw new AuthUnauthorizedError('设备凭证已失效，请重新配对。');
  }
  if (sessionResponse.statusCode !== 200) {
    throw new Error('认证会话请求失败。');
  }
  const sessionPayload = parseSessionPayload(sessionResponse.body);
  if (sessionPayload === undefined) {
    throw new Error('认证会话响应无效。');
  }
  const ttlSeconds = Math.max(60, sessionPayload.expiresInSeconds - 60);
  const cached: CachedSession = {
    sessionToken: sessionPayload.sessionToken,
    expiresAt: Date.now() + ttlSeconds * 1000
  };
  sessionCache.set(sessionCacheKey(pairing.deviceId, pairing), cached);
  return {
    sessionToken: sessionPayload.sessionToken,
    wsTicket: sessionPayload.wsTicket,
    clientNonce: clientNonce,
    serverNonce: serverNonce,
    expiresInSeconds: sessionPayload.expiresInSeconds
  };
}

export async function getValidSessionToken(pairing: StoredPairing,
  forceRefresh: boolean = false): Promise<string> {
  if (pairing.credential.length === 43 || pairing.privateKey === undefined || pairing.privateKey.length === 0) {
    return pairing.credential;
  }
  const key = sessionCacheKey(pairing.deviceId, pairing);
  if (!forceRefresh) {
    const cached = sessionCache.get(key);
    if (cached !== undefined) {
      if (cached.expiresAt > Date.now()) {
        return cached.sessionToken;
      }
      sessionCache.delete(key);
    }
  }
  const result = await exchangeChallenge(pairing);
  return result.sessionToken;
}

export function invalidateSessionToken(deviceId: string): void {
  const prefix = deviceId + '|';
  const staleKeys: string[] = [];
  sessionCache.forEach((_value: CachedSession, key: string) => {
    if (key.startsWith(prefix)) {
      staleKeys.push(key);
    }
  });
  for (let i = 0; i < staleKeys.length; i++) {
    sessionCache.delete(staleKeys[i]);
  }
}

export async function acquireWsTicket(pairing: StoredPairing): Promise<WsTicketGrant> {
  if (pairing.credential.length === 0 && pairing.privateKey !== undefined && pairing.privateKey.length > 0) {
    const result = await exchangeChallenge(pairing);
    return {
      wsTicket: result.wsTicket,
      clientNonce: result.clientNonce,
      serverNonce: result.serverNonce
    };
  }
  const clientNonce = randomBytes(32);
  const ticketBody: WsTicketRequestBody = { clientNonce: bytesToHex(clientNonce) };
  const ticketResponse = await postPinnedJson(pairing, '/v1/auth/ws-ticket', JSON.stringify(ticketBody),
    pairing.credential);
  if (ticketResponse.statusCode === 401 || ticketResponse.statusCode === 403) {
    throw new AuthUnauthorizedError('设备凭证已失效，请重新配对。');
  }
  if (ticketResponse.statusCode !== 200) {
    throw new Error('获取 WebSocket 票据失败。');
  }
  const payload = parseWsTicketPayload(ticketResponse.body);
  if (payload === undefined) {
    throw new Error('WebSocket 票据响应无效。');
  }
  return {
    wsTicket: payload.wsTicket,
    clientNonce: clientNonce,
    serverNonce: hexToBytes(payload.serverNonce)
  };
}

export async function verifyWsHelloServerProof(expectedPinBase64: string, deviceId: string,
  clientNonce: Uint8Array, serverNonce: Uint8Array, serverPublicKey?: string,
  serverProof?: string): Promise<boolean> {
  if (serverPublicKey === undefined || serverProof === undefined ||
    serverPublicKey.length === 0 || serverProof.length === 0) {
    return false;
  }
  const transcript = buildWsHelloTranscript(deviceId, clientNonce, serverNonce);
  return await verifyServerPinnedSignature(expectedPinBase64, serverPublicKey, transcript, serverProof);
}
