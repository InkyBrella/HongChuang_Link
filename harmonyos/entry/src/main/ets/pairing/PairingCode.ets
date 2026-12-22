/**
 * @file 配对邀请与配对凭证解析模块。
 * 解析 Windows 端生成的配对邀请 URI（hcl://pair/v1）载荷，严格校验
 * HTTPS 端点地址、CA 证书 DER、SPKI SHA-256 公钥指纹与配对令牌格式，
 * 并提供配对凭证及配对完成响应的结构化解析。
 */
import { util } from '@kit.ArkTS';

interface PairingPayload {
  version: number;
  baseUrl: string;
  caDer: string;
  spkiSha256: string;
  token: string;
}

interface PairedDevicePayload {
  deviceId?: string;
  credential?: string | null;
  privateKey?: string;
}

export interface PairingPreview {
  address: string;
  port: string;
  caDer: string;
  pin: string;
}

export interface PairingInvitation extends PairingPreview {
  token: string;
}

export interface PairingCredential {
  deviceId: string;
  credential: string;
  privateKey?: string;
}

/**
 * 校验目标是否为合法的 Windows 端点（IPv4 单播地址与 1-65535 端口）。
 */
export function isWindowsEndpoint(address: string, port: string): boolean {
  if (!/^(0|[1-9][0-9]{0,2})(\.(0|[1-9][0-9]{0,2})){3}$/.test(address) ||
    !/^[1-9][0-9]{0,4}$/.test(port) || Number(port) > 65535) {
    return false;
  }
  const octets = address.split('.');
  const first = Number(octets[0]);
  return first > 0 && first < 224 && octets.every((octet: string) => Number(octet) <= 255);
}

/**
 * 校验设备 ID 是否为 22 位 Base64URL 编码的合法格式。
 */
export function isValidPairedDeviceId(deviceId: string): boolean {
  return deviceId.length === 22 && /^[A-Za-z0-9_-]{21}[AQgw]$/.test(deviceId);
}

/**
 * 解析 hcl://pair/v1 配对邀请载荷，逐项校验版本、端点、CA 证书、
 * 公钥指纹与令牌，任一项不合法即返回 undefined。
 */
export function parsePairingCode(content: string): PairingInvitation | undefined {
  if (content.length > 8192) {
    return undefined;
  }
  try {
    const payload = JSON.parse(content) as PairingPayload | null;
    if (payload === null || payload.version !== 1 || Object.keys(payload).length !== 5 ||
      typeof payload.baseUrl !== 'string' || typeof payload.caDer !== 'string' ||
      typeof payload.spkiSha256 !== 'string' || typeof payload.token !== 'string') {
      return undefined;
    }
    const endpoint = /^https:\/\/([0-9.]+):([0-9]+)$/.exec(payload.baseUrl);
    if (endpoint === null || endpoint[0] !== payload.baseUrl || !isWindowsEndpoint(endpoint[1], endpoint[2])) {
      return undefined;
    }
    if (payload.caDer.length === 0 || payload.caDer.length > 7000 || payload.spkiSha256.length !== 44 ||
      payload.token.length !== 22 || !/^[A-Za-z0-9_-]{21}[AQgw]$/.test(payload.token)) {
      return undefined;
    }
    const codec = new util.Base64Helper();
    const ca = codec.decodeSync(payload.caDer);
    const pin = codec.decodeSync(payload.spkiSha256);
    if (ca[0] !== 0x30 || codec.encodeToStringSync(ca) !== payload.caDer ||
      pin.length !== 32 || codec.encodeToStringSync(pin) !== payload.spkiSha256) {
      return undefined;
    }
    return { address: endpoint[1], port: endpoint[2], caDer: payload.caDer, pin: payload.spkiSha256, token: payload.token };
  } catch (_) {
    return undefined;
  }
}

/**
 * 解析配对凭证 JSON，校验设备 ID 与凭证字段格式后还原结构化凭证。
 */
export function parsePairingCredential(content: string): PairingCredential | undefined {
  try {
    const result = JSON.parse(content) as PairingCredential | null;
    if (result === null || typeof result.deviceId !== 'string' || typeof result.credential !== 'string' ||
      !isValidPairedDeviceId(result.deviceId)) {
      return undefined;
    }
    if (result.credential.length === 43 && /^[A-Za-z0-9_-]{42}[AEIMQUYcgkosw048]$/.test(result.credential)) {
      return {
        deviceId: result.deviceId,
        credential: result.credential,
        privateKey: typeof result.privateKey === 'string' ? result.privateKey : undefined
      };
    }
    if (result.credential.length === 0 && typeof result.privateKey === 'string' &&
      result.privateKey.length > 0 && result.privateKey.length <= 512) {
      return { deviceId: result.deviceId, credential: result.credential, privateKey: result.privateKey };
    }
    return undefined;
  } catch (_) {
    return undefined;
  }
}

/**
 * 解析 Windows 配对完成响应，还原设备 ID 与会话凭证。
 */
export function parsePairedDeviceResponse(content: string): PairingCredential | undefined {
  try {
    const result = JSON.parse(content) as PairedDevicePayload | null;
    if (result === null || typeof result.deviceId !== 'string' || !isValidPairedDeviceId(result.deviceId)) {
      return undefined;
    }
    if (typeof result.credential === 'string' && result.credential.length > 0 &&
      (result.credential.length !== 43 || !/^[A-Za-z0-9_-]{42}[AEIMQUYcgkosw048]$/.test(result.credential))) {
      return undefined;
    }
    return {
      deviceId: result.deviceId,
      credential: typeof result.credential === 'string' ? result.credential : '',
      privateKey: typeof result.privateKey === 'string' ? result.privateKey : undefined
    };
  } catch (_) {
    return undefined;
  }
}
