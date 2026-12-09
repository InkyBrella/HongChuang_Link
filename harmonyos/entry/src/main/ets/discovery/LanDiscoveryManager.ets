import { connection, socket } from '@kit.NetworkKit';
import { util } from '@kit.ArkTS';
import { fetchDiscoverInfo, localPhoneDisplayName } from './PairRequestClient';

export const discoveryPort = 45876;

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

interface ByeFrame {
  type: string;
  version: number;
  instanceId: string;
}

let activeInstanceId: string = '';

function fallbackTempInstanceId(): string {
  return 'hm-' + Date.now().toString(36) + '-' + Math.floor(Math.random() * 1000000).toString(36);
}

function ensureActiveInstanceId(clientInstanceId: string): string {
  if (clientInstanceId.length > 0) {
    activeInstanceId = clientInstanceId;
  }
  if (activeInstanceId.length === 0) {
    activeInstanceId = fallbackTempInstanceId();
  }
  return activeInstanceId;
}

let udp: socket.UDPSocket | undefined = undefined;
let socketBound: boolean = false;
let responderEnabled: boolean = false;
let broadcastTimer: number = -1;
let broadcastTargets: string[] = [];
const cachedBeacons: Map<string, CachedBeaconEntry> = new Map<string, CachedBeaconEntry>();
const lastReplyMs: Map<string, number> = new Map<string, number>();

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
    instanceId: activeInstanceId,
    deviceName: localPhoneDisplayName(activeInstanceId),
    platform: 'harmonyos',
    httpsPort: 0
  };
  return beacon;
}

function buildPhoneProbe(): DiscoveryFrame {
  const probe: DiscoveryFrame = {
    type: 'hcl_probe',
    version: 1,
    instanceId: activeInstanceId,
    deviceName: localPhoneDisplayName(activeInstanceId),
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

async function ensureSocket(): Promise<void> {
  if (udp !== undefined && socketBound) {
    return;
  }
  if (udp !== undefined) {
    try {
      await udp.close();
    } catch (_) {
    }
    udp = undefined;
    socketBound = false;
  }
  const instance = socket.constructUDPSocketInstance();
  try {
    await instance.bind({ address: '0.0.0.0', port: discoveryPort, family: 1 });
  } catch (_) {
    try {
      await instance.bind({ address: '0.0.0.0', port: 0, family: 1 });
    } catch (_) {
      try {
        await instance.close();
      } catch (_) {
      }
      return;
    }
  }
  try {
    await instance.setExtraOptions({ broadcast: true, reuseAddress: true });
  } catch (_) {
  }
  instance.on('message', (info: socket.SocketMessageInfo) => {
    handleMessage(info);
  });
  udp = instance;
  socketBound = true;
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
      cachedBeacons.set(frame.instanceId, {
        beacon: frame,
        address: info.remoteInfo.address,
        seenMs: Date.now()
      });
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
    if (responderEnabled) {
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

async function broadcastPhoneBeacon(): Promise<void> {
  const instance = udp;
  if (instance === undefined) {
    return;
  }
  const payload = JSON.stringify(buildPhoneBeacon());
  for (let index = 0; index < broadcastTargets.length; index++) {
    try {
      await instance.send({
        data: payload,
        address: { address: broadcastTargets[index], port: discoveryPort, family: 1 }
      });
    } catch (_) {
    }
  }
}

async function broadcastPhoneBye(): Promise<void> {
  const instance = udp;
  if (instance === undefined || activeInstanceId.length === 0) {
    return;
  }
  const bye: ByeFrame = { type: 'hcl_bye', version: 1, instanceId: activeInstanceId };
  const payload = JSON.stringify(bye);
  const targets: string[] = broadcastTargets.length > 0 ? broadcastTargets : ['255.255.255.255'];
  for (let round = 0; round < 2; round++) {
    for (let index = 0; index < targets.length; index++) {
      try {
        await instance.send({
          data: payload,
          address: { address: targets[index], port: discoveryPort, family: 1 }
        });
      } catch (_) {
      }
    }
  }
}

function startBroadcastTimer(): void {
  if (broadcastTimer >= 0) {
    return;
  }
  broadcastTimer = setInterval(() => {
    broadcastPhoneBeacon().catch(() => {
    });
  }, 4000);
}

function stopBroadcastTimer(): void {
  if (broadcastTimer >= 0) {
    clearInterval(broadcastTimer);
    broadcastTimer = -1;
  }
}

export async function syncPhoneDiscoveryResponder(autoScanEnabled: boolean,
  knownIps: string[], clientInstanceId: string = ''): Promise<void> {
  ensureActiveInstanceId(clientInstanceId);
  if (!autoScanEnabled) {
    responderEnabled = false;
    stopBroadcastTimer();
    broadcastPhoneBye().catch(() => {
    });
    return;
  }
  responderEnabled = true;
  await ensureSocket();
  broadcastTargets = await resolveBroadcastTargets(knownIps);
  startBroadcastTimer();
  await broadcastPhoneBeacon();
}

export function stopPhoneDiscoveryResponder(): void {
  responderEnabled = false;
  stopBroadcastTimer();
  broadcastPhoneBye().catch(() => {
  });
}

async function enrichEntry(entry: CachedBeaconEntry, pairedSet: Set<string>): Promise<DiscoveredComputerInfo> {
  const beacon = entry.beacon;
  const fallbackPaired = pairedSet.has(beacon.instanceId);
  try {
    const detail = await fetchDiscoverInfo(entry.address, beacon.httpsPort);
    const resolved: DiscoveredComputerInfo = {
      address: entry.address,
      deviceName: beacon.deviceName,
      platform: beacon.platform,
      httpsPort: beacon.httpsPort,
      instanceId: beacon.instanceId,
      serverId: detail.serverId,
      caDer: detail.caDer,
      spkiSha256: detail.spkiSha256,
      isPaired: pairedSet.has(detail.serverId) || fallbackPaired,
      lastSeenMs: entry.seenMs
    };
    return resolved;
  } catch (_) {
    const fallback: DiscoveredComputerInfo = {
      address: entry.address,
      deviceName: beacon.deviceName,
      platform: beacon.platform,
      httpsPort: beacon.httpsPort,
      instanceId: beacon.instanceId,
      serverId: beacon.instanceId,
      caDer: '',
      spkiSha256: '',
      isPaired: fallbackPaired,
      lastSeenMs: entry.seenMs
    };
    return fallback;
  }
}

export async function discoverNearbyComputers(knownIps: string[],
  pairedServerIds: string[], clientInstanceId: string = ''): Promise<DiscoveredComputerInfo[]> {
  ensureActiveInstanceId(clientInstanceId);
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

  const tasks: Promise<DiscoveredComputerInfo>[] = [];
  for (let index = 0; index < entries.length; index++) {
    tasks.push(enrichEntry(entries[index], pairedSet));
  }
  return await Promise.all(tasks);
}
