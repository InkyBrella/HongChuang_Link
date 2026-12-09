import { common } from '@kit.AbilityKit';
import { fileIo } from '@kit.CoreFileKit';
import { connection as netConnection, http, webSocket } from '@kit.NetworkKit';
import { loadStoredPairingByDevice, StoredPairing } from '../pairing/PairingAsset';
import { pairedTransferRequest } from '../pairing/PairingConnection';
import {
  AutoConnectMode,
  loadAutoConnectMode,
  loadOrCreateClientInstanceId,
  loadPairedComputerRecords,
  markPairedComputerNeedsRepairing,
  PairedComputerRecord,
  saveAutoConnectMode,
  saveAutoScanEnabled,
  updatePairedComputerEndpoint,
  updatePairedComputerMeta
} from './DeviceSettingsStore';
import { isWindowsEndpoint } from '../pairing/PairingCode';
import { localPhoneDisplayName } from './PairRequestClient';

interface ControlAuthHeader {
  Authorization: string;
}

interface ControlInboundFrame {
  type: string;
  deviceId?: string;
  serverId?: string;
  deviceName?: string;
  autoConnectMode?: string;
  hasActiveOffer?: boolean;
  ts?: number;
  active?: boolean;
  offerId?: string;
  fileName?: string;
  size?: number;
  autoScanEnabled?: boolean;
}

interface ControlPingFrame {
  type: string;
  ts: number;
}

interface ControlHelloFrame {
  type: string;
  deviceName: string;
  clientInstanceId: string;
}

interface DeviceSelfPayload {
  deviceId?: string;
  serverId?: string;
  deviceName?: string;
}

type OnlineListener = (deviceId: string, online: boolean) => void;
type RevokedListener = (deviceId: string) => void;

export type ConnectOutcome = 'connected' | 'revoked' | 'unreachable';
export type OnlineTransitionListener = (deviceId: string, deviceName: string, online: boolean, isAuto: boolean) => void;

export interface ControlOfferNotice {
  deviceId: string;
  deviceName: string;
  active: boolean;
  offerId: string;
  fileName: string;
  size: number;
}

export type OfferChangedListener = (notice: ControlOfferNotice) => void;
export type PreferencesPushListener = (autoScanEnabled: boolean, autoConnectMode: AutoConnectMode) => void;

const pingIntervalMs = 20000;
const openTimeoutMs = 5000;
const inboundTimeoutMs = 45000;
const minBackoffMs = 1000;
const maxBackoffMs = 30000;

class ControlConnection {
  readonly deviceId: string;
  readonly socket: webSocket.WebSocket;
  deviceName: string = '';
  pingTimer: number = -1;
  closed: boolean = false;
  lastInboundMs: number = Date.now();

  constructor(deviceId: string, socket: webSocket.WebSocket) {
    this.deviceId = deviceId;
    this.socket = socket;
  }
}

export class ControlChannelManager {
  private static instance: ControlChannelManager | undefined = undefined;
  private readonly connections: Map<string, ControlConnection> = new Map<string, ControlConnection>();
  private readonly connecting: Set<string> = new Set<string>();
  private readonly manuallyDisconnected: Set<string> = new Set<string>();
  private readonly manualConnections: Map<string, AutoConnectMode> = new Map<string, AutoConnectMode>();
  private readonly online: Map<string, boolean> = new Map<string, boolean>();
  private readonly onlineListeners: OnlineListener[] = [];
  private readonly revokedListeners: RevokedListener[] = [];
  private readonly onlineTransitionListeners: OnlineTransitionListener[] = [];
  private readonly offerChangedListeners: OfferChangedListener[] = [];
  private readonly preferencesListeners: PreferencesPushListener[] = [];
  private reconnectTimer: number = -1;
  private backoffMs: number = minBackoffMs;
  private reconciling: boolean = false;
  private netWatcherRegistered: boolean = false;
  private activeTransferCount: number = 0;
  private backgroundSuspended: boolean = false;
  private context: common.Context | undefined = undefined;

  static shared(): ControlChannelManager {
    if (ControlChannelManager.instance === undefined) {
      ControlChannelManager.instance = new ControlChannelManager();
    }
    return ControlChannelManager.instance;
  }

  isComputerOnline(deviceId: string): boolean {
    return this.online.get(deviceId) === true;
  }

  onOnlineChanged(listener: OnlineListener): void {
    this.onlineListeners.push(listener);
  }

  onRevoked(listener: RevokedListener): void {
    this.revokedListeners.push(listener);
  }

  onOnlineTransition(listener: OnlineTransitionListener): void {
    this.onlineTransitionListeners.push(listener);
  }

  offOnlineTransition(listener: OnlineTransitionListener): void {
    const index = this.onlineTransitionListeners.indexOf(listener);
    if (index >= 0) {
      this.onlineTransitionListeners.splice(index, 1);
    }
  }

  onOfferChanged(listener: OfferChangedListener): void {
    this.offerChangedListeners.push(listener);
  }

  onPreferencesPushed(listener: PreferencesPushListener): void {
    this.preferencesListeners.push(listener);
  }

  private notifyOnline(deviceId: string, online: boolean): void {
    this.online.set(deviceId, online);
    for (let index = 0; index < this.onlineListeners.length; index++) {
      this.onlineListeners[index](deviceId, online);
    }
  }

  private notifyRevoked(deviceId: string): void {
    for (let index = 0; index < this.revokedListeners.length; index++) {
      this.revokedListeners[index](deviceId);
    }
  }

  private notifyOnlineTransition(deviceId: string, deviceName: string, online: boolean, isAuto: boolean): void {
    for (let index = 0; index < this.onlineTransitionListeners.length; index++) {
      this.onlineTransitionListeners[index](deviceId, deviceName, online, isAuto);
    }
  }

  private caPem(caDer: string): string {
    const normalized = caDer.replace(/\s/g, '');
    const lines = normalized.match(/.{1,64}/g) ?? [];
    return '-----BEGIN CERTIFICATE-----\n' + lines.join('\n') + '\n-----END CERTIFICATE-----\n';
  }

  private writeCa(context: common.Context, deviceId: string, caDer: string): string {
    const caPath = context.filesDir + '/control-ca-' + deviceId + '.pem';
    const file = fileIo.openSync(caPath, fileIo.OpenMode.CREATE | fileIo.OpenMode.READ_WRITE | fileIo.OpenMode.TRUNC);
    try {
      fileIo.writeSync(file.fd, this.caPem(caDer));
    } finally {
      fileIo.closeSync(file.fd);
    }
    return caPath;
  }

  async connectComputer(context: common.Context, deviceId: string): Promise<boolean> {
    return (await this.connectComputerDetailed(context, deviceId, false)) === 'connected';
  }

  async connectComputerDetailed(context: common.Context, deviceId: string,
    isAuto: boolean = false): Promise<ConnectOutcome> {
    this.context = context;
    if (!isAuto) {
      this.manuallyDisconnected.delete(deviceId);
      this.manualConnections.set(deviceId, await loadAutoConnectMode(context));
    } else if (this.manuallyDisconnected.has(deviceId)) {
      return 'unreachable';
    }
    if (this.isComputerOnline(deviceId)) {
      return 'connected';
    }
    if (this.connecting.has(deviceId)) {
      return 'unreachable';
    }
    this.connecting.add(deviceId);
    try {
      const pairing: StoredPairing | undefined = await loadStoredPairingByDevice(deviceId);
      if (pairing === undefined) {
        return 'unreachable';
      }
      const clientInstanceId = await loadOrCreateClientInstanceId(context);
      let selfResponseCode = 0;
      let resolvedName = '';
      let resolvedServerId = '';
      try {
        const selfResponse = await pairedTransferRequest(pairing, http.RequestMethod.GET, '/v1/devices/self',
          undefined, 4000, 0);
        selfResponseCode = selfResponse.responseCode;
        if (selfResponseCode === 200 && typeof selfResponse.result === 'string') {
          const selfPayload = JSON.parse(selfResponse.result) as DeviceSelfPayload | null;
          if (selfPayload !== null) {
            resolvedName = typeof selfPayload.deviceName === 'string' ? selfPayload.deviceName : '';
            resolvedServerId = typeof selfPayload.serverId === 'string' ? selfPayload.serverId : '';
          }
        }
      } catch (_) {
        return 'unreachable';
      }
      if (selfResponseCode === 401) {
        this.manuallyDisconnected.delete(deviceId);
        this.disconnectComputer(deviceId, false);
        await markPairedComputerNeedsRepairing(context, deviceId, true);
        this.notifyRevoked(deviceId);
        return 'revoked';
      }
      if (selfResponseCode === 200) {
        try {
          await updatePairedComputerMeta(context, deviceId, resolvedName, resolvedServerId, Date.now());
        } catch (_) {
        }
        await markPairedComputerNeedsRepairing(context, deviceId, false);
      }
      let caPath = '';
      try {
        caPath = this.writeCa(context, deviceId, pairing.caDer);
      } catch (_) {
        return 'unreachable';
      }
      const authHeader: ControlAuthHeader = { Authorization: 'Bearer ' + pairing.credential };
      const ws = webSocket.createWebSocket();
      const connection = new ControlConnection(deviceId, ws);
      connection.deviceName = resolvedName.length > 0 ? resolvedName : 'Windows 电脑';
      this.connections.set(deviceId, connection);
      const displayName = localPhoneDisplayName(clientInstanceId);
      const opened = new Promise<boolean>((resolve: (value: boolean) => void) => {
        let settled = false;
        const settle = (value: boolean): void => {
          if (!settled) {
            settled = true;
            resolve(value);
          }
        };
        const timer: number = setTimeout(() => {
          settle(false);
        }, openTimeoutMs);
        ws.on('open', () => {
          clearTimeout(timer);
          if (connection.closed) {
            settle(false);
            return;
          }
          connection.lastInboundMs = Date.now();
          this.notifyOnline(deviceId, true);
          if (connection.pingTimer < 0) {
            connection.pingTimer = setInterval(() => {
              this.sendPing(connection);
            }, pingIntervalMs);
          }
          const hello: ControlHelloFrame = {
            type: 'hello',
            deviceName: displayName,
            clientInstanceId: clientInstanceId
          };
          ws.send(JSON.stringify(hello)).catch(() => {
          });
          this.notifyOnlineTransition(deviceId, connection.deviceName, true, isAuto);
          settle(true);
        });
        ws.on('message', (error, data) => {
          if (error !== undefined && error !== null) {
            return;
          }
          this.handleFrame(deviceId, data);
        });
        ws.on('close', () => {
          clearTimeout(timer);
          this.teardown(connection);
          settle(false);
        });
        ws.on('error', () => {
          clearTimeout(timer);
          this.teardown(connection);
          settle(false);
        });
      });
      try {
        const created = await ws.connect(
          'wss://' + pairing.address + ':' + pairing.port + '/v1/control?token=' +
            encodeURIComponent(pairing.credential),
          { header: authHeader, caPath: caPath, proxy: 'no-proxy', pingInterval: 20, pongTimeout: 15 });
        if (!created) {
          this.teardown(connection);
          return 'unreachable';
        }
      } catch (_) {
        this.teardown(connection);
        return 'unreachable';
      }
      const didOpen = await opened;
      if (!didOpen) {
        this.teardown(connection);
        ws.close({ code: 1000, reason: 'connect timeout' }).catch(() => {
        });
        return 'unreachable';
      }
      return 'connected';
    } finally {
      this.connecting.delete(deviceId);
    }
  }

  private sendPing(connection: ControlConnection): void {
    if (connection.closed) {
      return;
    }
    if (Date.now() - connection.lastInboundMs > inboundTimeoutMs) {
      this.teardown(connection);
      connection.socket.close({ code: 1000, reason: 'heartbeat timeout' }).catch(() => {
      });
      this.scheduleReconnectSoon();
      return;
    }
    const ping: ControlPingFrame = { type: 'ping', ts: Date.now() };
    connection.socket.send(JSON.stringify(ping)).catch(() => {
      this.teardown(connection);
    });
  }

  private handleFrame(deviceId: string, data: string | ArrayBuffer): void {
    if (typeof data !== 'string') {
      return;
    }
    let frame: ControlInboundFrame | null;
    try {
      frame = JSON.parse(data) as ControlInboundFrame | null;
    } catch (_) {
      return;
    }
    if (frame === null || typeof frame.type !== 'string') {
      return;
    }
    const activeConn = this.connections.get(deviceId);
    if (activeConn !== undefined) {
      activeConn.lastInboundMs = Date.now();
    }
    if (frame.type === 'pong') {
      return;
    }
    if (frame.type === 'hello') {
      this.handleHelloFrame(deviceId, frame, activeConn);
    } else if (frame.type === 'offer_changed') {
      this.handleOfferChangedFrame(deviceId, frame, activeConn);
    } else if (frame.type === 'preferences') {
      this.handlePreferencesFrame(frame).catch(() => {
      });
    } else if (frame.type === 'revoked') {
      if (typeof frame.deviceId === 'string' && frame.deviceId.length > 0 && frame.deviceId !== deviceId) {
        return;
      }
      this.manuallyDisconnected.delete(deviceId);
      const targetConn = this.connections.get(deviceId);
      if (targetConn !== undefined) {
        this.teardown(targetConn, true, true);
        targetConn.socket.close({ code: 1000, reason: 'revoked' }).catch(() => {
        });
      } else {
        this.notifyOnline(deviceId, false);
      }
      if (this.context !== undefined) {
        markPairedComputerNeedsRepairing(this.context, deviceId, true).catch(() => {
        });
      }
      this.notifyRevoked(deviceId);
    } else if (frame.type === 'disconnect') {
      if (typeof frame.deviceId === 'string' && frame.deviceId.length > 0 && frame.deviceId !== deviceId) {
        return;
      }
      this.manuallyDisconnected.add(deviceId);
      const targetConn = this.connections.get(deviceId);
      if (targetConn !== undefined) {
        this.teardown(targetConn);
        targetConn.socket.close({ code: 1000, reason: 'peer disconnect' }).catch(() => {
        });
      } else {
        this.notifyOnline(deviceId, false);
      }
    }
  }

  private handleHelloFrame(deviceId: string, frame: ControlInboundFrame,
    activeConn: ControlConnection | undefined): void {
    const context = this.context;
    if (context === undefined) {
      return;
    }
    const hasName = typeof frame.deviceName === 'string';
    const hasServerId = typeof frame.serverId === 'string';
    if (!hasName && !hasServerId) {
      return;
    }
    if (activeConn !== undefined && typeof frame.deviceName === 'string' && frame.deviceName.length > 0) {
      activeConn.deviceName = frame.deviceName;
    }
    updatePairedComputerMeta(context, deviceId,
      typeof frame.deviceName === 'string' ? frame.deviceName : '',
      typeof frame.serverId === 'string' ? frame.serverId : '', Date.now()).catch(() => {
    });
  }

  private handleOfferChangedFrame(deviceId: string, frame: ControlInboundFrame,
    activeConn: ControlConnection | undefined): void {
    const notice: ControlOfferNotice = {
      deviceId: deviceId,
      deviceName: activeConn !== undefined ? activeConn.deviceName : 'Windows 电脑',
      active: frame.active === true,
      offerId: typeof frame.offerId === 'string' ? frame.offerId : '',
      fileName: typeof frame.fileName === 'string' ? frame.fileName : '',
      size: typeof frame.size === 'number' ? frame.size : 0
    };
    for (let index = 0; index < this.offerChangedListeners.length; index++) {
      this.offerChangedListeners[index](notice);
    }
  }

  private async handlePreferencesFrame(frame: ControlInboundFrame): Promise<void> {
    const context = this.context;
    if (context === undefined) {
      return;
    }
    const mode: AutoConnectMode = frame.autoConnectMode === 'never' || frame.autoConnectMode === 'allPaired'
      ? frame.autoConnectMode : 'defaultOnly';
    const scan = typeof frame.autoScanEnabled === 'boolean' ? frame.autoScanEnabled : true;
    try {
      await saveAutoScanEnabled(context, scan);
      await saveAutoConnectMode(context, mode);
    } catch (_) {
    }
    for (let index = 0; index < this.preferencesListeners.length; index++) {
      this.preferencesListeners[index](scan, mode);
    }
    this.applyAutoConnectPolicy(context).catch(() => {
    });
  }

  private teardown(connection: ControlConnection, suppressTransition: boolean = false,
    suppressReconnect: boolean = false): void {
    if (connection.closed) {
      return;
    }
    connection.closed = true;
    if (connection.pingTimer >= 0) {
      clearInterval(connection.pingTimer);
      connection.pingTimer = -1;
    }
    const current = this.connections.get(connection.deviceId);
    if (current === connection) {
      this.connections.delete(connection.deviceId);
      const wasOnline = this.online.get(connection.deviceId) === true;
      this.notifyOnline(connection.deviceId, false);
      if (wasOnline && !suppressTransition) {
        this.notifyOnlineTransition(connection.deviceId, connection.deviceName, false, false);
      }
      if (wasOnline && !suppressReconnect && !this.backgroundSuspended &&
        !this.manuallyDisconnected.has(connection.deviceId)) {
        this.scheduleReconnectSoon();
      }
    }
  }

  disconnectComputer(deviceId: string, markManual: boolean = true, suppressTransition: boolean = false): void {
    if (markManual && deviceId.length > 0) {
      this.manuallyDisconnected.add(deviceId);
      this.manualConnections.delete(deviceId);
    }
    const connection = this.connections.get(deviceId);
    if (connection === undefined) {
      this.notifyOnline(deviceId, false);
      return;
    }
    this.teardown(connection, suppressTransition, true);
    connection.socket.close({ code: 1000, reason: 'client disconnect' }).catch(() => {
    });
  }

  disconnectAll(): void {
    const ids: string[] = [];
    this.connections.forEach((connection: ControlConnection, deviceId: string) => {
      ids.push(deviceId);
    });
    for (let index = 0; index < ids.length; index++) {
      this.disconnectComputer(ids[index], false);
    }
    this.manualConnections.clear();
  }

  beginActiveTransfer(): void {
    this.activeTransferCount++;
  }

  endActiveTransfer(): void {
    if (this.activeTransferCount > 0) {
      this.activeTransferCount--;
    }
  }

  hasActiveTransfer(): boolean {
    return this.activeTransferCount > 0;
  }

  suspendForBackground(): void {
    if (this.hasActiveTransfer()) {
      return;
    }
    this.backgroundSuspended = true;
    this.stopReconnectLoop();
    const ids: string[] = [];
    this.connections.forEach((connection: ControlConnection, deviceId: string) => {
      ids.push(deviceId);
    });
    for (let index = 0; index < ids.length; index++) {
      this.disconnectComputer(ids[index], false, true);
    }
  }

  async resumeOnForeground(context: common.Context): Promise<void> {
    this.context = context;
    this.backgroundSuspended = false;
    this.backoffMs = minBackoffMs;
    this.ensureNetWatcher();
    await this.applyAutoConnectPolicy(context);
  }

  private stopReconnectLoop(): void {
    if (this.reconnectTimer >= 0) {
      clearTimeout(this.reconnectTimer);
      this.reconnectTimer = -1;
    }
  }

  private scheduleReconnect(delayMs: number): void {
    if (this.reconnectTimer >= 0) {
      return;
    }
    const context = this.context;
    if (context === undefined) {
      return;
    }
    this.reconnectTimer = setTimeout(() => {
      this.reconnectTimer = -1;
      this.reconnectTick(context).catch(() => {
      });
    }, delayMs);
  }

  private scheduleReconnectSoon(): void {
    this.backoffMs = minBackoffMs;
    this.scheduleReconnect(minBackoffMs);
  }

  private ensureNetWatcher(): void {
    if (this.netWatcherRegistered) {
      return;
    }
    try {
      const netConn = netConnection.createNetConnection();
      netConn.register(() => {
      });
      netConn.on('netAvailable', () => {
        if (!this.backgroundSuspended && this.context !== undefined) {
          this.backoffMs = minBackoffMs;
          this.applyAutoConnectPolicy(this.context).catch(() => {
          });
        }
      });
      this.netWatcherRegistered = true;
    } catch (_) {
    }
  }

  private async reconnectTick(context: common.Context): Promise<void> {
    const mode: AutoConnectMode = await loadAutoConnectMode(context);
    if (mode === 'never') {
      this.stopReconnectLoop();
      this.disconnectAll();
      return;
    }
    await this.reconcileConnections(context, mode);
  }

  private async reconcileConnections(context: common.Context, mode: AutoConnectMode): Promise<boolean> {
    if (this.backgroundSuspended) {
      return false;
    }
    if (this.reconciling) {
      return false;
    }
    this.reconciling = true;
    try {
      const records: PairedComputerRecord[] = await loadPairedComputerRecords(context);
      const wanted: Set<string> = new Set<string>();
      for (let index = 0; index < records.length; index++) {
        const record = records[index];
        const shouldConnect = (mode === 'allPaired' || record.isDefault) && record.needsRepairing !== true &&
          !this.manuallyDisconnected.has(record.deviceId);
        if (shouldConnect) {
          wanted.add(record.deviceId);
        }
      }
      const active: string[] = [];
      this.connections.forEach((connection: ControlConnection, deviceId: string) => {
        active.push(deviceId);
      });
      for (let index = 0; index < active.length; index++) {
        const activeId = active[index];
        if (wanted.has(activeId)) {
          continue;
        }
        const manualMode: AutoConnectMode | undefined = this.manualConnections.get(activeId);
        if (manualMode !== undefined && manualMode === mode) {
          continue;
        }
        this.manualConnections.delete(activeId);
        this.disconnectComputer(activeId, false);
      }
      const targets: string[] = [];
      wanted.forEach((deviceId: string) => {
        targets.push(deviceId);
      });
      let anyConnected = false;
      for (let index = 0; index < targets.length; index++) {
        const target = targets[index];
        if (this.isComputerOnline(target)) {
          anyConnected = true;
          continue;
        }
        if (this.connecting.has(target)) {
          continue;
        }
        try {
          const outcome = await this.connectComputerDetailed(context, target, true);
          if (outcome === 'connected') {
            anyConnected = true;
          }
        } catch (_) {
        }
      }
      let needsRetry = false;
      wanted.forEach((deviceId: string) => {
        if (!this.isComputerOnline(deviceId)) {
          needsRetry = true;
        }
      });
      if (!needsRetry) {
        return false;
      }
      if (anyConnected) {
        this.backoffMs = minBackoffMs;
      }
      const delayMs = this.backoffMs;
      this.backoffMs = Math.min(this.backoffMs * 2, maxBackoffMs);
      this.stopReconnectLoop();
      this.scheduleReconnect(delayMs);
      return true;
    } finally {
      this.reconciling = false;
    }
  }

  async tryUpdateComputerEndpoint(context: common.Context, deviceId: string, candidateAddress: string,
    candidatePort: string, autoConnectAfter: boolean = true): Promise<boolean> {
    if (!isWindowsEndpoint(candidateAddress, candidatePort)) {
      return false;
    }
    const records: PairedComputerRecord[] = await loadPairedComputerRecords(context);
    let record: PairedComputerRecord | undefined = undefined;
    for (let index = 0; index < records.length; index++) {
      if (records[index].deviceId === deviceId) {
        record = records[index];
        break;
      }
    }
    const stored: StoredPairing | undefined = await loadStoredPairingByDevice(deviceId);
    if (record === undefined || stored === undefined) {
      return false;
    }
    const candidatePairing: StoredPairing = {
      address: candidateAddress,
      port: candidatePort,
      caDer: stored.caDer,
      pin: stored.pin,
      deviceId: stored.deviceId,
      credential: stored.credential
    };
    let responseCode = 0;
    let payload: DeviceSelfPayload | null = null;
    try {
      const resp = await pairedTransferRequest(candidatePairing, http.RequestMethod.GET, '/v1/devices/self',
        undefined, 3500, 0);
      responseCode = resp.responseCode;
      if (resp.responseCode === 200 && typeof resp.result === 'string') {
        payload = JSON.parse(resp.result) as DeviceSelfPayload | null;
      }
    } catch (_) {
      return false;
    }
    if (responseCode !== 200 || payload === null) {
      return false;
    }
    const serverId = typeof payload.serverId === 'string' ? payload.serverId : '';
    if (serverId.length === 0 || (record.serverId.length > 0 && serverId !== record.serverId)) {
      return false;
    }
    const saved = await updatePairedComputerEndpoint(context, deviceId, candidateAddress, candidatePort);
    await updatePairedComputerMeta(context, deviceId,
      typeof payload.deviceName === 'string' ? payload.deviceName : '', serverId, Date.now());
    if (!saved) {
      return false;
    }
    this.disconnectComputer(deviceId, false);
    this.notifyOnline(deviceId, false);
    if (autoConnectAfter) {
      await this.connectComputerDetailed(context, deviceId, false);
    }
    return true;
  }

  async handlePeerEndpointHint(hintServerId: string, remoteAddress: string, httpsPort: number): Promise<void> {
    if (this.context === undefined || hintServerId.length === 0 || remoteAddress.length === 0) {
      return;
    }
    const records: PairedComputerRecord[] = await loadPairedComputerRecords(this.context);
    let record: PairedComputerRecord | undefined = undefined;
    for (let index = 0; index < records.length; index++) {
      if (records[index].serverId === hintServerId) {
        record = records[index];
        break;
      }
    }
    if (record === undefined || record.needsRepairing === true || this.isComputerOnline(record.deviceId) ||
      this.connecting.has(record.deviceId)) {
      return;
    }
    const portText = String(httpsPort);
    if (record.address === remoteAddress && record.port === portText) {
      if (!this.backgroundSuspended && !this.manuallyDisconnected.has(record.deviceId)) {
        this.backoffMs = minBackoffMs;
        await this.applyAutoConnectPolicy(this.context);
      }
      return;
    }
    await this.tryUpdateComputerEndpoint(this.context, record.deviceId, remoteAddress, portText,
      !this.manuallyDisconnected.has(record.deviceId));
  }

  async connectByServerWake(serverId: string, remoteAddress: string, httpsPort: number): Promise<void> {
    if (this.context === undefined) {
      return;
    }
    const records: PairedComputerRecord[] = await loadPairedComputerRecords(this.context);
    let matched: PairedComputerRecord | undefined = undefined;
    for (let index = 0; index < records.length; index++) {
      const record = records[index];
      if ((serverId.length > 0 && record.serverId === serverId) ||
        (record.address === remoteAddress && record.port === String(httpsPort))) {
        matched = record;
        break;
      }
    }
    if (matched === undefined) {
      return;
    }
    this.manuallyDisconnected.delete(matched.deviceId);
    if (!this.isComputerOnline(matched.deviceId) && !this.connecting.has(matched.deviceId)) {
      await this.connectComputerDetailed(this.context, matched.deviceId, false);
    }
  }

  async applyAutoConnectPolicy(context: common.Context): Promise<void> {
    this.context = context;
    this.ensureNetWatcher();
    const mode: AutoConnectMode = await loadAutoConnectMode(context);
    if (mode === 'never') {
      this.stopReconnectLoop();
      this.disconnectAll();
      return;
    }
    await this.reconcileConnections(context, mode);
  }
}

export function controlChannelManager(): ControlChannelManager {
  return ControlChannelManager.shared();
}
