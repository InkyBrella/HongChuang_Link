/**
 * 局域网 UDP 发现管理器。
 * 职责：监听 UDP 45876 被动信标，按需发送 hcl_probe 脉冲获取电脑在线提示。
 * 身份：使用每次启动随机生成的临时发现 ID，不做周期性手机广播，降低可追踪性。
 * 生命周期：信标缓存 30 秒过期，并受 32 条总量与每 IP 2 条上限约束。
 * 安全边界：发现阶段只暴露地址与端口，证书与 /v1/discover/info 仅在用户选中目标后才拉取。
 */
import { deviceInfo } from '@kit.BasicServicesKit';
import { connection, socket } from '@kit.NetworkKit';
import { util } from '@kit.ArkTS';
import { hilog } from '@kit.PerformanceAnalysisKit';

export const discoveryPort = 45876;

const logDomain: number = 0x0000;
const logTag: string = 'HclDiscovery';

export type ConnectWakeHandler = (serverId: string, address: string, httpsPort: number) => void;

let connectWakeHandler: ConnectWakeHandler | undefined = undefined;

export function setConnectWakeHandler(handler: ConnectWakeHandler | undefined): void {
  connectWakeHandler = handler;
}

export type EndpointHintHandler = (serverId: string, address: string, httpsPort: number) => void;

let endpointHintHandler: EndpointHintHandler | undefined = undefined;
const lastHintMs: Map<string, number> = new Map<string, number>();

export function setEndpointHintHandler(handler: EndpointHintHandler | undefined): void {
  endpointHintHandler = handler;
}

function notifyEndpointHint(serverId: string, address: string, httpsPort: number): void {
  if (endpointHintHandler === undefined || serverId.length === 0 || address.length === 0) {
    return;
  }
  const key = serverId + '|' + address + ':' + String(httpsPort);
  const now = Date.now();
  const last = lastHintMs.get(key);
  if (last !== undefined && now - last < 5000) {
    return;
  }
  lastHintMs.set(key, now);
  endpointHintHandler(serverId, address, httpsPort);
}

export interface DiscoveredComputerInfo {
  address: string;
  deviceName: string;
  platform: string;
  httpsPort: number;
  instanceId: string;
  serverId: string;
  caDer: string;
  spkiSha256: string;
  isPaired: boolean;
  lastSeenMs: number;
}

interface DiscoveryFrame {
  type: string;
  version: number;
  instanceId: string;
  deviceName: string;
  platform: string;
  httpsPort: number;
  serverId?: string;
}

interface CachedBeaconEntry {
  beacon: DiscoveryFrame;
  address: string;
  seenMs: number;
}

let activeInstanceId: string = '';

function randomHex32(): string {
  const partOne = Math.floor(Math.random() * 0xFFFFFFFF).toString(16).padStart(8, '0');
  const partTwo = Math.floor(Math.random() * 0xFFFFFFFF).toString(16).padStart(8, '0');
  return partOne + partTwo;
}

const ephemeralDiscoveryId: string = 'hm-' + randomHex32();

function ensureActiveInstanceId(_clientInstanceId: string): string {
  activeInstanceId = ephemeralDiscoveryId;
  return activeInstanceId;
}

function genericPhoneDisplayName(): string {
  const market = typeof deviceInfo.marketName === 'string' ? deviceInfo.marketName.trim() : '';
  if (market.length > 0) {
    return market;
  }
  const product = typeof deviceInfo.productModel === 'string' ? deviceInfo.productModel.trim() : '';
  if (product.length > 0) {
    return product;
  }
  return 'HarmonyOS 手机';
}

const maxCachedBeacons: number = 32;
const maxBeaconsPerIp: number = 2;

let udp: socket.UDPSocket | undefined = undefined;
let socketBound: boolean = false;
let socketGeneration: number = 0;
let ensureSocketPromise: Promise<void> | undefined = undefined;
let closingSocketPromise: Promise<void> | undefined = undefined;
let responderEnabled: boolean = false;
let broadcastTimer: number = -1;
let broadcastTargets: string[] = [];
const cachedBeacons: Map<string, CachedBeaconEntry> = new Map<string, CachedBeaconEntry>();
const lastReplyMs: Map<string, number> = new Map<string, number>();
const pairedResponderServerIds: Set<string> = new Set<string>();
const pairedResponderIps: Set<string> = new Set<string>();

function parseFrame(text: string): DiscoveryFrame | undefined {
  if (text.length === 0 || text.length > 2048) {
    return undefined;
  }
  let raw: DiscoveryFrame | null;
  try {
    raw = JSON.parse(text) as DiscoveryFrame | null;
  } catch (_) {
    return undefined;
  }
  if (raw === null || typeof raw.type !== 'string' || raw.version !== 1) {
    return undefined;
  }
  if (raw.type === 'hcl_probe') {
    const probeFrame: DiscoveryFrame = {
      type: 'hcl_probe',
      version: 1,
      instanceId: typeof raw.instanceId === 'string' ? raw.instanceId : '',
      deviceName: typeof raw.deviceName === 'string' ? raw.deviceName : '',
      platform: typeof raw.platform === 'string' ? raw.platform : '',
      httpsPort: typeof raw.httpsPort === 'number' ? raw.httpsPort : 0
    };
    return probeFrame;
  }
  if (raw.type === 'hcl_connect') {
    const connectFrame: DiscoveryFrame = {
      type: 'hcl_connect',
      version: 1,
      instanceId: typeof raw.instanceId === 'string' ? raw.instanceId : '',
      deviceName: typeof raw.deviceName === 'string' ? raw.deviceName : '',
      platform: typeof raw.platform === 'string' ? raw.platform : '',
      httpsPort: typeof raw.httpsPort === 'number' ? raw.httpsPort : 0,
      serverId: typeof raw.serverId === 'string' ? raw.serverId : ''
    };
    return connectFrame;
  }
  if (typeof raw.instanceId !== 'string' || raw.instanceId.length === 0 ||
    typeof raw.deviceName !== 'string' || typeof raw.platform !== 'string' ||
    typeof raw.httpsPort !== 'number') {
    return undefined;
  }
  return raw;
}

function buildPhoneBeacon(): DiscoveryFrame {
  const beacon: DiscoveryFrame = {
    type: 'hcl_beacon',
    version: 1,
    instanceId: ephemeralDiscoveryId,
    deviceName: genericPhoneDisplayName(),
    platform: 'harmonyos',
    httpsPort: 0
  };
  return beacon;
}

function buildPhoneProbe(): DiscoveryFrame {
  const probe: DiscoveryFrame = {
    type: 'hcl_probe',
    version: 1,
    instanceId: ephemeralDiscoveryId,
    deviceName: genericPhoneDisplayName(),
    platform: 'harmonyos',
    httpsPort: 0
  };
  return probe;
}

function delay(ms: number): Promise<void> {
  return new Promise<void>((resolve: () => void) => {
    setTimeout(() => resolve(), ms);
  });
}

function computeBroadcast(address: string, prefixLength: number): string | undefined {
  if (prefixLength < 8 || prefixLength > 30) {
    return undefined;
  }
  const parts = address.split('.');
  if (parts.length !== 4) {
    return undefined;
  }
  const octets: number[] = [];
  for (let index = 0; index < 4; index++) {
    const value = parseInt(parts[index], 10);
    if (isNaN(value) || value < 0 || value > 255) {
      return undefined;
    }
    octets.push(value);
  }
  const ipNum = (((octets[0] << 24) >>> 0) + (octets[1] << 16) + (octets[2] << 8) + octets[3]) >>> 0;
  const mask = prefixLength === 0 ? 0 : ((0xFFFFFFFF << (32 - prefixLength)) >>> 0);
  const broadcastNum = (ipNum | (~mask >>> 0)) >>> 0;
  const b0 = (broadcastNum >>> 24) & 0xFF;
  const b1 = (broadcastNum >>> 16) & 0xFF;
  const b2 = (broadcastNum >>> 8) & 0xFF;
  const b3 = broadcastNum & 0xFF;
  return b0 + '.' + b1 + '.' + b2 + '.' + b3;
}

async function resolveBroadcastTargets(knownIps: string[]): Promise<string[]> {
  const targets: string[] = ['255.255.255.255'];
  const seen: Set<string> = new Set<string>();
  seen.add('255.255.255.255');
  const add = (value: string): void => {
    if (value.length > 0 && !seen.has(value)) {
      seen.add(value);
      targets.push(value);
    }
  };
  try {
    const net = await connection.getDefaultNet();
    const props = await connection.getConnectionProperties(net);
    const linkAddresses = props.linkAddresses;
    if (linkAddresses !== undefined && linkAddresses !== null) {
      for (let index = 0; index < linkAddresses.length; index++) {
        const link = linkAddresses[index];
        const broadcast = computeBroadcast(link.address.address, link.prefixLength);
        if (broadcast !== undefined) {
          add(broadcast);
        }
      }
    }
  } catch (_) {
  }
  for (let index = 0; index < knownIps.length; index++) {
    add(knownIps[index]);
  }
  return targets;
}

function formatError(error: Object | undefined): string {
  if (error === undefined || error === null) {
    return 'unknown';
  }
  try {
    return JSON.stringify(error);
  } catch (_) {
    return String(error);
  }
}

function releaseActiveSocket(expectedInstance?: socket.UDPSocket): void {
  if (expectedInstance !== undefined && udp !== expectedInstance) {
    return;
  }
  const previous = udp;
  udp = undefined;
  socketBound = false;
  if (previous === undefined) {
    return;
  }
  try {
    previous.off('message');
    previous.off('error');
    previous.off('close');
  } catch (_) {
  }
  const closeTask = previous.close().catch(() => {
  });
  const pendingClose = closingSocketPromise;
  const chained = pendingClose !== undefined
    ? Promise.all([pendingClose, closeTask]).then(() => undefined)
    : closeTask;
  closingSocketPromise = chained;
  chained.finally(() => {
    if (closingSocketPromise === chained) {
      closingSocketPromise = undefined;
    }
  });
}

async function ensureSocketOnce(): Promise<void> {
  if (closingSocketPromise !== undefined) {
    await closingSocketPromise;
  }
  if (udp !== undefined && socketBound) {
    return;
  }
  if (udp !== undefined) {
    releaseActiveSocket(udp);
    if (closingSocketPromise !== undefined) {
      await closingSocketPromise;
    }
  }
  const generation = ++socketGeneration;
  const instance = socket.constructUDPSocketInstance();
  instance.on('message', (info: socket.SocketMessageInfo) => {
    if (udp !== instance) {
      return;
    }
    try {
      handleMessage(info);
    } catch (error) {
      hilog.warn(logDomain, logTag, 'handleMessage failed: %{public}s', formatError(error as Object));
    }
  });
  instance.on('error', (error: Object) => {
    hilog.warn(logDomain, logTag, 'UDPSocket error: %{public}s', formatError(error));
    if (udp === instance) {
      socketGeneration++;
      releaseActiveSocket(instance);
    }
  });
  instance.on('close', () => {
    if (udp === instance) {
      udp = undefined;
      socketBound = false;
    }
  });
  try {
    await instance.bind({ address: '0.0.0.0', port: discoveryPort, family: 1 });
  } catch (bindError) {
    hilog.warn(logDomain, logTag, 'bind UDP %{public}d failed, fallback to port 0: %{public}s',
      discoveryPort, formatError(bindError as Object));
    try {
      await instance.bind({ address: '0.0.0.0', port: 0, family: 1 });
    } catch (fallbackError) {
      hilog.warn(logDomain, logTag, 'bind UDP fallback port 0 failed: %{public}s',
        formatError(fallbackError as Object));
      try {
        instance.off('message');
        instance.off('error');
        instance.off('close');
        await instance.close();
      } catch (_) {
      }
      return;
    }
  }
  if (socketGeneration !== generation) {
    try {
      instance.off('message');
      instance.off('error');
      instance.off('close');
      await instance.close();
    } catch (_) {
    }
    return;
  }
  try {
    await instance.setExtraOptions({ broadcast: true, reuseAddress: true });
  } catch (optionError) {
    hilog.warn(logDomain, logTag, 'setExtraOptions failed: %{public}s', formatError(optionError as Object));
  }
  if (socketGeneration !== generation) {
    try {
      instance.off('message');
      instance.off('error');
      instance.off('close');
      await instance.close();
    } catch (_) {
    }
    return;
  }
  udp = instance;
  socketBound = true;
}

async function ensureSocket(): Promise<void> {
  if (udp !== undefined && socketBound && closingSocketPromise === undefined) {
    return;
  }
  if (ensureSocketPromise !== undefined) {
    await ensureSocketPromise;
    if (udp !== undefined && socketBound) {
      return;
    }
  }
  const task = ensureSocketOnce();
  ensureSocketPromise = task;
  try {
    await task;
  } finally {
    if (ensureSocketPromise === task) {
      ensureSocketPromise = undefined;
    }
  }
}

function insertCachedBeacon(frame: DiscoveryFrame, address: string): void {
  if (!cachedBeacons.has(frame.instanceId)) {
    const sameIpKeys: string[] = [];
    let sameIpCount = 0;
    cachedBeacons.forEach((entry: CachedBeaconEntry, key: string) => {
      if (entry.address === address) {
        sameIpCount++;
        sameIpKeys.push(key);
      }
    });
    if (sameIpCount >= maxBeaconsPerIp) {
      let oldestKey = '';
      let oldestMs = Number.MAX_SAFE_INTEGER;
      for (let index = 0; index < sameIpKeys.length; index++) {
        const entry = cachedBeacons.get(sameIpKeys[index]);
        if (entry !== undefined && entry.seenMs < oldestMs) {
          oldestMs = entry.seenMs;
          oldestKey = sameIpKeys[index];
        }
      }
      if (oldestKey.length > 0) {
        cachedBeacons.delete(oldestKey);
      }
    }
    if (cachedBeacons.size >= maxCachedBeacons) {
      let staleKey = '';
      let staleMs = Number.MAX_SAFE_INTEGER;
      cachedBeacons.forEach((entry: CachedBeaconEntry, key: string) => {
        if (entry.seenMs < staleMs) {
          staleMs = entry.seenMs;
          staleKey = key;
        }
      });
      if (staleKey.length > 0) {
        cachedBeacons.delete(staleKey);
      }
    }
  }
  cachedBeacons.set(frame.instanceId, {
    beacon: frame,
    address: address,
    seenMs: Date.now()
  });
}

function handleMessage(info: socket.SocketMessageInfo): void {
  const text = new util.TextDecoder('utf-8').decodeToString(new Uint8Array(info.message));
  const frame = parseFrame(text);
  if (frame === undefined) {
    return;
  }
  if (activeInstanceId.length > 0 && frame.instanceId === activeInstanceId) {
    return;
  }
  if (frame.type === 'hcl_beacon') {
    if (frame.platform === 'windows' && frame.httpsPort >= 1 && frame.httpsPort <= 65535) {
      insertCachedBeacon(frame, info.remoteInfo.address);
      notifyEndpointHint(frame.instanceId, info.remoteInfo.address, frame.httpsPort);
    }
    return;
  }
  if (frame.type === 'hcl_connect') {
    if (frame.httpsPort >= 1 && frame.httpsPort <= 65535 && connectWakeHandler !== undefined) {
      connectWakeHandler(frame.serverId !== undefined ? frame.serverId : '',
        info.remoteInfo.address, frame.httpsPort);
    }
    if (frame.httpsPort >= 1 && frame.httpsPort <= 65535) {
      const hintServerId = frame.serverId !== undefined && frame.serverId.length > 0 ?
        frame.serverId : frame.instanceId;
      notifyEndpointHint(hintServerId, info.remoteInfo.address, frame.httpsPort);
    }
    return;
  }
  if (frame.type === 'hcl_probe') {
    const alreadyPaired =
      (frame.instanceId.length > 0 && pairedResponderServerIds.has(frame.instanceId)) ||
      (frame.instanceId.length === 0 && pairedResponderIps.has(info.remoteInfo.address));
    if (alreadyPaired) {
      if (frame.platform === 'windows' && frame.httpsPort >= 1 && frame.httpsPort <= 65535 &&
        frame.instanceId.length > 0) {
        notifyEndpointHint(frame.instanceId, info.remoteInfo.address, frame.httpsPort);
        return;
      }
    } else if (responderEnabled) {
      maybeReplyToProbe(info);
    }
  }
}

function maybeReplyToProbe(info: socket.SocketMessageInfo): void {
  const address = info.remoteInfo.address;
  if (address.length === 0) {
    return;
  }
  const now = Date.now();
  const last = lastReplyMs.get(address);
  if (last !== undefined && now - last < 2000) {
    return;
  }
  lastReplyMs.set(address, now);
  const targetPort = info.remoteInfo.port > 0 ? info.remoteInfo.port : discoveryPort;
  sendPhoneBeacon(address, targetPort).catch(() => {
  });
  if (targetPort !== discoveryPort) {
    sendPhoneBeacon(address, discoveryPort).catch(() => {
    });
  }
}

async function sendPhoneBeacon(address: string, port: number): Promise<void> {
  const instance = udp;
  if (instance === undefined) {
    return;
  }
  try {
    await instance.send({
      data: JSON.stringify(buildPhoneBeacon()),
      address: { address: address, port: port, family: 1 }
    });
  } catch (_) {
  }
}

function stopBroadcastTimer(): void {
  if (broadcastTimer >= 0) {
    clearInterval(broadcastTimer);
    broadcastTimer = -1;
  }
}

export async function syncPhoneDiscoveryResponder(autoScanEnabled: boolean,
  knownIps: string[], clientInstanceId: string = '', pairedServerIds: string[] = []): Promise<void> {
  ensureActiveInstanceId(clientInstanceId);
  pairedResponderServerIds.clear();
  for (let index = 0; index < pairedServerIds.length; index++) {
    pairedResponderServerIds.add(pairedServerIds[index]);
  }
  pairedResponderIps.clear();
  for (let index = 0; index < knownIps.length; index++) {
    pairedResponderIps.add(knownIps[index]);
  }
  if (!autoScanEnabled) {
    responderEnabled = false;
    stopBroadcastTimer();
    socketGeneration++;
    releaseActiveSocket();
    return;
  }
  responderEnabled = true;
  await ensureSocket();
  broadcastTargets = await resolveBroadcastTargets(knownIps);
}

export function stopPhoneDiscoveryResponder(): void {
  responderEnabled = false;
  stopBroadcastTimer();
  socketGeneration++;
  releaseActiveSocket();
}

function toDiscoveredInfo(entry: CachedBeaconEntry, pairedSet: Set<string>): DiscoveredComputerInfo {
  const beacon = entry.beacon;
  const info: DiscoveredComputerInfo = {
    address: entry.address,
    deviceName: beacon.deviceName,
    platform: beacon.platform,
    httpsPort: beacon.httpsPort,
    instanceId: beacon.instanceId,
    serverId: beacon.instanceId,
    caDer: '',
    spkiSha256: '',
    isPaired: pairedSet.has(beacon.instanceId),
    lastSeenMs: entry.seenMs
  };
  return info;
}

export async function discoverNearbyComputers(knownIps: string[],
  pairedServerIds: string[], clientInstanceId: string = ''): Promise<DiscoveredComputerInfo[]> {
  ensureActiveInstanceId(clientInstanceId);
  pairedResponderServerIds.clear();
  for (let index = 0; index < pairedServerIds.length; index++) {
    pairedResponderServerIds.add(pairedServerIds[index]);
  }
  await ensureSocket();
  const instance = udp;
  if (instance === undefined) {
    return [];
  }
  const targets = await resolveBroadcastTargets(knownIps);
  const probePayload = JSON.stringify(buildPhoneProbe());
  const beaconPayload = JSON.stringify(buildPhoneBeacon());

  const sendPulse = async (): Promise<void> => {
    for (let index = 0; index < targets.length; index++) {
      try {
        await instance.send({
          data: probePayload,
          address: { address: targets[index], port: discoveryPort, family: 1 }
        });
      } catch (_) {
      }
      try {
        await instance.send({
          data: beaconPayload,
          address: { address: targets[index], port: discoveryPort, family: 1 }
        });
      } catch (_) {
      }
    }
  };

  await sendPulse();
  await delay(350);
  await sendPulse();
  await delay(350);
  await sendPulse();
  await delay(700);

  const now = Date.now();
  const stale: string[] = [];
  cachedBeacons.forEach((entry: CachedBeaconEntry, key: string) => {
    if (now - entry.seenMs > 30000) {
      stale.push(key);
    }
  });
  for (let index = 0; index < stale.length; index++) {
    cachedBeacons.delete(stale[index]);
  }

  const pairedSet: Set<string> = new Set<string>();
  for (let index = 0; index < pairedServerIds.length; index++) {
    pairedSet.add(pairedServerIds[index]);
  }

  const entries: CachedBeaconEntry[] = [];
  cachedBeacons.forEach((entry: CachedBeaconEntry, _key: string) => {
    entries.push(entry);
  });

  const results: DiscoveredComputerInfo[] = [];
  for (let index = 0; index < entries.length; index++) {
    results.push(toDiscoveredInfo(entries[index], pairedSet));
  }
  return results;
}
