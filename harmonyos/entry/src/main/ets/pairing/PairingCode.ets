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

export function isWindowsEndpoint(address: string, port: string): boolean {
  if (!/^(0|[1-9][0-9]{0,2})(\.(0|[1-9][0-9]{0,2})){3}$/.test(address) ||
    !/^[1-9][0-9]{0,4}$/.test(port) || Number(port) > 65535) {
    return false;
  }
  const octets = address.split('.');
  const first = Number(octets[0]);
  return first > 0 && first < 224 && octets.every((octet: string) => Number(octet) <= 255);
}

export function isValidPairedDeviceId(deviceId: string): boolean {
  return deviceId.length === 22 && /^[A-Za-z0-9_-]{21}[AQgw]$/.test(deviceId);
}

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
