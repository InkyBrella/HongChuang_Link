/**
 * 控制通道生命周期管理器。
 * 职责：维护经认证的 /v1/control?ticket=<wsTicket> WSS 连接与在线状态。
 * 安全边界：收到 hello.serverProof 并通过 SPKI 钉扎校验后才标记在线，失败即断开。
 * 并发：单例管理多设备连接，重连采用指数退避并结合网络/信标唤醒，20s ping、45s 入站超时。
 * 时钟同步：认证通过后周期交换 clock.sync / clock.sync.ack 四时间戳，估算时钟偏移与最小往返时延。
 * 事件补拉：上线后按本地游标调用 GET /v1/events 增量补拉 offer_changed / message.new 事件，
 * 实时帧与补拉结果共用事件 ID 去重，message.new 记录入站消息并回执 message.ack。
 * 生命周期：回到后台且无进行中传输时挂起连接，前台恢复后按自动连接策略重建。
 */
import { common } from '@kit.AbilityKit';
import { batteryInfo } from '@kit.BasicServicesKit';
import { preferences } from '@kit.ArkData';
import { fileIo } from '@kit.CoreFileKit';
import { BusinessError, systemDateTime } from '@kit.BasicServicesKit';
import { connection as netConnection, http, webSocket } from '@kit.NetworkKit';
import { cryptoFramework } from '@kit.CryptoArchitectureKit';
import { util } from '@kit.ArkTS';
import { hilog } from '@kit.PerformanceAnalysisKit';
import { loadStoredPairingByDevice, setPairingFilesDir, StoredPairing } from '../pairing/PairingAsset';
import { PairedResponse, pairedTransferRequest } from '../pairing/PairingConnection';
import { closeAllTrustedSessions, evictTrustedSession } from '../pairing/TrustedDeviceSession';
import {
  acquireWsTicket,
  AuthUnauthorizedError,
  invalidateSessionToken,
  verifyWsHelloServerProof,
  WsTicketGrant
} from '../pairing/DeviceKeyAuth';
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
import {
  flushPendingMessages,
  hasEventIdSeen,
  InboundComputerMessage,
  loadLastEventSeq,
  markEventIdSeen,
  MessageContentKind,
  recordInboundComputerMessage,
  resetDeviceEventCursorOnly,
  saveLastEventSeq,
  syncServerEpoch
} from '../messages/MessageClient';
import { isWindowsEndpoint } from '../pairing/PairingCode';
import { localPhoneDisplayName } from './PairRequestClient';

interface ControlEventPayload {
  active?: boolean;
  offerId?: string;
  fileName?: string;
  size?: number;
  queueIndex?: number;
  queueTotal?: number;
  messageId?: string;
  kind?: string;
  title?: string;
  content?: string;
  createdAtMs?: number;
  senderName?: string;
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
  queueIndex?: number;
  queueTotal?: number;
  autoScanEnabled?: boolean;
  serverPublicKey?: string;
  serverProof?: string;
  v?: number;
  seq?: number;
  id?: string;
  latestSeq?: number;
  payload?: ControlEventPayload;
  t1?: number;
  t2?: number;
  t3?: number;
  serverEpoch?: string;
  enabled?: boolean;
  reason?: string;
}

interface ServerEventItem {
  v?: number;
  seq?: number;
  id?: string;
  type?: string;
  ts?: number;
  payload?: ControlEventPayload;
}

interface EventsQueryResponse {
  deviceId?: string;
  afterSeq?: number;
  latestSeq?: number;
  truncated?: boolean;
  events?: ServerEventItem[];
  serverEpoch?: string;
  hasMore?: boolean;
}

interface ControlMessageAckFrame {
  type: string;
  messageId: string;
  seq: number;
}

interface ControlClockSyncFrame {
  type: string;
  t1: number;
}

interface ClockSample {
  rttUs: number;
  offsetUs: number;
  syncedAtMs: number;
}

export interface ClockSyncSnapshot {
  sampleCount: number;
  offsetUs: number;
  minRttUs: number;
  lastSyncedAtMs: number;
}

interface ControlPingFrame {
  type: string;
  ts: number;
  batteryPercent?: number;
  isCharging?: boolean;
}

interface ControlHelloFrame {
  type: string;
  deviceName: string;
  clientInstanceId: string;
  batteryPercent?: number;
  isCharging?: boolean;
}

interface BatterySnapshot {
  percent: number;
  isCharging: boolean;
}

function readLocalBatterySnapshot(): BatterySnapshot | undefined {
  try {
    const rawPercent: number = batteryInfo.batterySOC;
    if (!Number.isFinite(rawPercent) || rawPercent < 0 || rawPercent > 100) {
      return undefined;
    }
    const chargeState = batteryInfo.chargingStatus;
    const isCharging: boolean = chargeState === batteryInfo.BatteryChargeState.ENABLE ||
      chargeState === batteryInfo.BatteryChargeState.FULL;
    return { percent: Math.round(rawPercent), isCharging: isCharging };
  } catch (_) {
    return undefined;
  }
}

interface DeviceSelfPayload {
  deviceId?: string;
  serverId?: string;
  deviceName?: string;
}

/** 电脑端遥控授权状态快照（服务端 remote_control_state 帧的本地投影）。 */
export interface RemoteControlStateSnapshot {
  deviceId: string;
  enabled: boolean;
  reason: string;
}

/** 鼠标按键白名单：左键 / 右键 / 双击左键 / 左键按下 / 左键抬起。 */
export type RemoteMouseButton = 'left' | 'right' | 'double_left' | 'left_down' | 'left_up';

/** 遥控按键动作白名单（严格 11 个，须与 Windows 端 W3 协议一字不差对齐）。 */
export type RemoteKeyAction =
  'ppt_prev' | 'ppt_next' | 'ppt_start' | 'ppt_exit' | 'ppt_black' |
    'media_play_pause' | 'media_prev' | 'media_next' | 'vol_up' | 'vol_down' | 'vol_mute';

export type RemoteControlStateListener = (snapshot: RemoteControlStateSnapshot) => void;

interface RemoteMoveOutboundFrame {
  type: string;
  kind: string;
  dx: number;
  dy: number;
}

interface RemoteScrollOutboundFrame {
  type: string;
  kind: string;
  dy: number;
}

interface RemoteClickOutboundFrame {
  type: string;
  kind: string;
  button: string;
}

interface RemoteKeyOutboundFrame {
  type: string;
  kind: string;
  action: string;
}

interface RemoteControlPresenceOutboundFrame {
  type: string;
  active: boolean;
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
  queueIndex?: number;
  queueTotal?: number;
}

export type OfferChangedListener = (notice: ControlOfferNotice) => void;
export type PreferencesPushListener = (autoScanEnabled: boolean, autoConnectMode: AutoConnectMode) => void;

const pingIntervalMs = 20000;
const openTimeoutMs = 5000;
const inboundTimeoutMs = 45000;
const minBackoffMs = 1000;
const maxBackoffMs = 30000;
const clockSyncIntervalMs = 5000;
const clockSyncConvergedIntervalMs = 60000;
const maxClockSamples = 8;
const maxMemoryEventIds = 64;
const maxPendingFramesBeforeAuth = 32;
/** 消息模块的事件游标首选项名与键前缀：游标回退时需直接写存储（常规保存接口仅允许前进）。 */
const messageEventsPrefName = 'hongchuang-link-messages';
const lastEventSeqKeyPrefix = 'last-seq-';
const emptyEventPayload: ControlEventPayload = {};
const remoteMoveLimit = 320;
const remoteScrollLimit = 600;

class ControlConnection {
  readonly deviceId: string;
  readonly socket: webSocket.WebSocket;
  deviceName: string = '';
  pingTimer: number = -1;
  clockTimer: number = -1;
  closed: boolean = false;
  lastInboundMs: number = Date.now();
  expectedPin: string = '';
  pairingSnapshot: StoredPairing | undefined = undefined;
  clientNonce: Uint8Array = new Uint8Array(0);
  serverNonce: Uint8Array = new Uint8Array(0);
  authenticated: boolean = false;
  isAutoConnect: boolean = false;
  clockSamples: ClockSample[] = [];
  clockTimerSlowed: boolean = false;
  pendingClockSendWallUs: number = 0;
  pendingClockSendMonoUs: number = 0;
  pendingFramesBeforeAuth: ControlInboundFrame[] = [];
  onAuthenticated: (() => void) | undefined = undefined;
  onAuthFailed: (() => void) | undefined = undefined;

  constructor(deviceId: string, socket: webSocket.WebSocket) {
    this.deviceId = deviceId;
    this.socket = socket;
  }
}

/** 获取微秒级单调时钟：优先使用系统启动以来的运行时间，失败时退化为壁钟。 */
function monotonicMicros(): number {
  try {
    return Math.trunc(systemDateTime.getUptime(systemDateTime.TimeType.STARTUP, true) / 1000);
  } catch (_) {
    return Date.now() * 1000;
  }
}

/** 四舍五入取整并限幅到 [-limit, limit]，非法数值归零。 */
function clampRoundedInt(value: number, limit: number): number {
  if (!Number.isFinite(value)) {
    return 0;
  }
  const rounded = Math.round(value);
  if (rounded > limit) {
    return limit;
  }
  if (rounded < -limit) {
    return -limit;
  }
  return rounded;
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

  hasAnyOnline(): boolean {
    let found = false;
    this.online.forEach((isUp: boolean) => {
      if (isUp) {
        found = true;
      }
    });
    return found;
  }
  private reconnectTimer: number = -1;
  private backoffMs: number = minBackoffMs;
  private reconciling: boolean = false;
  private netWatcherRegistered: boolean = false;
  private netConn: netConnection.NetConnection | undefined = undefined;
  private activeTransferCount: number = 0;
  private backgroundSuspended: boolean = false;
  private context: common.Context | undefined = undefined;
  private readonly lastWakeMs: Map<string, number> = new Map<string, number>();
  private readonly clockSnapshots: Map<string, ClockSyncSnapshot> = new Map<string, ClockSyncSnapshot>();
  private readonly recentEventIdsByDevice: Map<string, string[]> = new Map<string, string[]>();
  private readonly eventSyncingDevices: Set<string> = new Set<string>();
  private readonly incompleteEventSyncDevices: Set<string> = new Set<string>();
  private readonly eventSyncRetryTimers: Map<string, number> = new Map<string, number>();
  private readonly eventSyncRetryCount: Map<string, number> = new Map<string, number>();
  private readonly inboundChainByDevice: Map<string, Promise<void>> = new Map<string, Promise<void>>();
  private readonly remoteControlStates: Map<string, RemoteControlStateSnapshot> =
    new Map<string, RemoteControlStateSnapshot>();
  private remotePresenceDeviceId: string = '';
  private remotePresencePageMounted: boolean = false;
  private remotePresenceAppInForeground: boolean = true;
  private readonly remoteControlStateListeners: RemoteControlStateListener[] = [];

  private enqueueDeviceInboundWork(deviceId: string, work: () => Promise<void>): Promise<void> {
    const prev: Promise<void> = this.inboundChainByDevice.get(deviceId) ?? Promise.resolve();
    const next: Promise<void> = prev.then(async () => {
      await work();
    }).catch(() => {
    });
    this.inboundChainByDevice.set(deviceId, next);
    return next;
  }

  static shared(): ControlChannelManager {
    if (ControlChannelManager.instance === undefined) {
      ControlChannelManager.instance = new ControlChannelManager();
    }
    return ControlChannelManager.instance;
  }

  isComputerOnline(deviceId: string): boolean {
    return this.online.get(deviceId) === true;
  }

  getClockSyncSnapshot(deviceId: string): ClockSyncSnapshot | undefined {
    return this.clockSnapshots.get(deviceId);
  }

  /** 查询目标电脑当前遥控授权状态；未收到任何推送时保守返回未授权。 */
  getRemoteControlState(deviceId: string): RemoteControlStateSnapshot {
    const state = this.remoteControlStates.get(deviceId);
    if (state !== undefined) {
      return state;
    }
    return { deviceId: deviceId, enabled: false, reason: 'disabled' };
  }

  /** 订阅遥控授权状态变化，返回取消订阅函数。 */
  subscribeRemoteControlState(listener: RemoteControlStateListener): () => void {
    this.remoteControlStateListeners.push(listener);
    return () => {
      this.unsubscribeRemoteControlState(listener);
    };
  }

  unsubscribeRemoteControlState(listener: RemoteControlStateListener): void {
    const index = this.remoteControlStateListeners.indexOf(listener);
    if (index >= 0) {
      this.remoteControlStateListeners.splice(index, 1);
    }
  }

  private notifyRemoteControlState(snapshot: RemoteControlStateSnapshot): void {
    this.remoteControlStates.set(snapshot.deviceId, snapshot);
    for (let index = 0; index < this.remoteControlStateListeners.length; index++) {
      this.remoteControlStateListeners[index](snapshot);
    }
  }

  private handleRemoteControlStateFrame(deviceId: string, frame: ControlInboundFrame): void {
    const reason: string = typeof frame.reason === 'string' ? frame.reason : '';
    const snapshot: RemoteControlStateSnapshot = {
      deviceId: deviceId,
      enabled: frame.enabled === true,
      reason: reason
    };
    const previous = this.remoteControlStates.get(deviceId);
    if (previous !== undefined && previous.enabled === snapshot.enabled && previous.reason === snapshot.reason) {
      return;
    }
    this.notifyRemoteControlState(snapshot);
  }

  /** 连接断开/撤销后复位授权，防止重连前 UI 残留「已授权」导致误发包。 */
  private resetRemoteControlState(deviceId: string): void {
    const previous = this.remoteControlStates.get(deviceId);
    if (previous === undefined) {
      return;
    }
    if (!previous.enabled && previous.reason.length === 0) {
      return;
    }
    this.notifyRemoteControlState({ deviceId: deviceId, enabled: false, reason: 'disabled' });
  }

  private authenticatedConnection(deviceId: string): ControlConnection | undefined {
    const connection = this.connections.get(deviceId);
    if (connection === undefined || connection.closed || !connection.authenticated) {
      return undefined;
    }
    return connection;
  }

  private sendRemoteFrame(connection: ControlConnection, payload: string): boolean {
    connection.socket.send(payload).catch(() => {
    });
    return true;
  }

  /** 相对移动（dx/dy 为像素增量，内置取整与 [-320,320] 限幅）。 */
  sendRemoteMove(deviceId: string, dx: number, dy: number): boolean {
    const connection = this.authenticatedConnection(deviceId);
    if (connection === undefined) {
      return false;
    }
    const outDx = clampRoundedInt(dx, remoteMoveLimit);
    const outDy = clampRoundedInt(dy, remoteMoveLimit);
    if (outDx === 0 && outDy === 0) {
      return false;
    }
    const frame: RemoteMoveOutboundFrame = { type: 'remote_input', kind: 'move', dx: outDx, dy: outDy };
    return this.sendRemoteFrame(connection, JSON.stringify(frame));
  }

  /** 滚轮纵向增量（内置取整与 [-600,600] 限幅）。 */
  sendRemoteScroll(deviceId: string, dy: number): boolean {
    const connection = this.authenticatedConnection(deviceId);
    if (connection === undefined) {
      return false;
    }
    const outDy = clampRoundedInt(dy, remoteScrollLimit);
    if (outDy === 0) {
      return false;
    }
    const frame: RemoteScrollOutboundFrame = { type: 'remote_input', kind: 'scroll', dy: outDy };
    return this.sendRemoteFrame(connection, JSON.stringify(frame));
  }

  /** 鼠标点击 / 按住释放（left / right / double_left / left_down / left_up）。 */
  sendRemoteClick(deviceId: string, button: RemoteMouseButton): boolean {
    const connection = this.authenticatedConnection(deviceId);
    if (connection === undefined) {
      return false;
    }
    if (button !== 'left' && button !== 'right' && button !== 'double_left' &&
      button !== 'left_down' && button !== 'left_up') {
      return false;
    }
    const frame: RemoteClickOutboundFrame = { type: 'remote_input', kind: 'click', button: button };
    return this.sendRemoteFrame(connection, JSON.stringify(frame));
  }

  /** 遥控按键动作（11 个白名单动作）。 */
  sendRemoteKey(deviceId: string, action: RemoteKeyAction): boolean {
    const connection = this.authenticatedConnection(deviceId);
    if (connection === undefined) {
      return false;
    }
    const frame: RemoteKeyOutboundFrame = { type: 'remote_input', kind: 'key', action: action };
    return this.sendRemoteFrame(connection, JSON.stringify(frame));
  }

  private sendRemotePresence(deviceId: string, active: boolean): boolean {
    if (deviceId.length === 0) {
      return false;
    }
    const connection = this.authenticatedConnection(deviceId);
    if (connection === undefined) {
      return false;
    }
    const frame: RemoteControlPresenceOutboundFrame = { type: 'remote_control_presence', active: active };
    return this.sendRemoteFrame(connection, JSON.stringify(frame));
  }

  /** 报告当前手机端是否停留在无线触控与 PPT 遥控页面（仅前台停留时视为正在操控）。 */
  setRemoteControlPagePresence(deviceId: string, mounted: boolean): void {
    const previousId = this.remotePresenceDeviceId;
    if (previousId.length > 0 && previousId !== deviceId && this.remotePresencePageMounted) {
      this.sendRemotePresence(previousId, false);
    }
    if (mounted) {
      this.remotePresencePageMounted = true;
      this.remotePresenceDeviceId = deviceId;
      if (deviceId.length > 0) {
        this.sendRemotePresence(deviceId, this.remotePresenceAppInForeground);
      }
      return;
    }
    if (deviceId.length === 0 || deviceId === previousId) {
      this.remotePresencePageMounted = false;
      this.remotePresenceDeviceId = '';
    }
    this.sendRemotePresence(deviceId.length > 0 ? deviceId : previousId, false);
  }

  /** 联动前后台切换：退后台立即报送 inactive（保留页面挂载态以便回前台恢复 active）。 */
  notifyRemotePresenceForegroundChanged(inForeground: boolean): void {
    if (this.remotePresenceAppInForeground === inForeground) {
      return;
    }
    this.remotePresenceAppInForeground = inForeground;
    if (this.remotePresencePageMounted && this.remotePresenceDeviceId.length > 0) {
      this.sendRemotePresence(this.remotePresenceDeviceId, inForeground);
    }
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
    if (this.offerChangedListeners.indexOf(listener) < 0) {
      this.offerChangedListeners.push(listener);
    }
  }

  offOfferChanged(listener: OfferChangedListener): void {
    const index = this.offerChangedListeners.indexOf(listener);
    if (index >= 0) {
      this.offerChangedListeners.splice(index, 1);
    }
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

  private async computeCaHash12(caDer: string): Promise<string> {
    const md: cryptoFramework.Md = cryptoFramework.createMd('SHA256');
    const input: cryptoFramework.DataBlob = {
      data: new util.TextEncoder().encodeInto(caDer.replace(/\s/g, ''))
    };
    md.updateSync(input);
    const digest: cryptoFramework.DataBlob = md.digestSync();
    let hex = '';
    for (let index = 0; index < 6 && index < digest.data.length; index++) {
      const value = digest.data[index];
      hex += value < 16 ? '0' + value.toString(16) : value.toString(16);
    }
    return hex;
  }

  private async writeCa(context: common.Context, deviceId: string, caDer: string): Promise<string> {
    const caHash12 = await this.computeCaHash12(caDer);
    const caPath = context.filesDir + '/control-ca-' + deviceId + '-' + caHash12 + '.pem';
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
    setPairingFilesDir(context.filesDir);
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
      let ticketGrant: WsTicketGrant;
      try {
        ticketGrant = await acquireWsTicket(pairing);
      } catch (err) {
        if (err instanceof AuthUnauthorizedError) {
          this.manuallyDisconnected.delete(deviceId);
          invalidateSessionToken(deviceId);
          this.notifyOnline(deviceId, false);
          await markPairedComputerNeedsRepairing(context, deviceId, true).catch(() => {
          });
          resetDeviceEventCursorOnly(context, deviceId).catch(() => {
          });
          this.notifyRevoked(deviceId);
          return 'revoked';
        }
        return 'unreachable';
      }
      let caPath = '';
      try {
        caPath = await this.writeCa(context, deviceId, pairing.caDer);
      } catch (_) {
        return 'unreachable';
      }
      const ws = webSocket.createWebSocket();
      const connection = new ControlConnection(deviceId, ws);
      connection.deviceName = 'Windows 电脑';
      connection.expectedPin = pairing.pin;
      connection.pairingSnapshot = pairing;
      connection.clientNonce = ticketGrant.clientNonce;
      connection.serverNonce = ticketGrant.serverNonce;
      connection.isAutoConnect = isAuto;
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
        connection.onAuthenticated = (): void => {
          clearTimeout(timer);
          settle(true);
        };
        connection.onAuthFailed = (): void => {
          clearTimeout(timer);
          settle(false);
        };
        ws.on('open', () => {
          if (connection.closed) {
            settle(false);
            return;
          }
          connection.lastInboundMs = Date.now();
          const battery = readLocalBatterySnapshot();
          const hello: ControlHelloFrame = battery !== undefined
            ? {
              type: 'hello',
              deviceName: displayName,
              clientInstanceId: clientInstanceId,
              batteryPercent: battery.percent,
              isCharging: battery.isCharging
            }
            : {
              type: 'hello',
              deviceName: displayName,
              clientInstanceId: clientInstanceId
            };
          ws.send(JSON.stringify(hello)).catch(() => {
          });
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
          'wss://' + pairing.address + ':' + pairing.port + '/v1/control?ticket=' +
            encodeURIComponent(ticketGrant.wsTicket),
          { caPath: caPath, proxy: 'no-proxy', pingInterval: 20, pongTimeout: 15 });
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
      await markPairedComputerNeedsRepairing(context, deviceId, false).catch(() => {
      });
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
    const battery = readLocalBatterySnapshot();
    const ping: ControlPingFrame = battery !== undefined
      ? {
        type: 'ping',
        ts: Date.now(),
        batteryPercent: battery.percent,
        isCharging: battery.isCharging
      }
      : { type: 'ping', ts: Date.now() };
    connection.socket.send(JSON.stringify(ping)).catch(() => {
      this.teardown(connection);
    });
  }

  private sendClockSync(connection: ControlConnection): void {
    if (connection.closed || !connection.authenticated) {
      return;
    }
    const wallT1: number = Date.now() * 1000;
    connection.pendingClockSendWallUs = wallT1;
    connection.pendingClockSendMonoUs = monotonicMicros();
    const frame: ControlClockSyncFrame = { type: 'clock.sync', t1: wallT1 };
    connection.socket.send(JSON.stringify(frame)).catch(() => {
    });
  }

  private handleClockSyncAck(deviceId: string, frame: ControlInboundFrame,
    activeConn: ControlConnection): void {
    if (typeof frame.t1 !== 'number' || typeof frame.t2 !== 'number' || typeof frame.t3 !== 'number') {
      return;
    }
    const t4: number = Date.now() * 1000;
    let elapsedUs: number = t4 - frame.t1;
    if (activeConn.pendingClockSendWallUs === frame.t1 && activeConn.pendingClockSendMonoUs > 0) {
      // 优先使用单调时钟差计算流逝时间，彻底免疫壁钟 NTP 回拨导致的 RTT 失真
      elapsedUs = Math.max(0, monotonicMicros() - activeConn.pendingClockSendMonoUs);
    }
    const t4Effective: number = frame.t1 + elapsedUs;
    const rttUs: number = Math.max(0, elapsedUs - Math.max(0, frame.t3 - frame.t2));
    const offsetUs: number = Math.trunc(((frame.t2 - frame.t1) + (frame.t3 - t4Effective)) / 2);
    const sample: ClockSample = { rttUs: rttUs, offsetUs: offsetUs, syncedAtMs: Date.now() };
    activeConn.clockSamples.push(sample);
    while (activeConn.clockSamples.length > maxClockSamples) {
      activeConn.clockSamples.shift();
    }
    let best: ClockSample | undefined = undefined;
    for (let index = 0; index < activeConn.clockSamples.length; index++) {
      const current: ClockSample = activeConn.clockSamples[index];
      if (best === undefined || current.rttUs < best.rttUs) {
        best = current;
      }
    }
    if (best === undefined) {
      return;
    }
    const previous: ClockSyncSnapshot | undefined = this.clockSnapshots.get(deviceId);
    const snapshot: ClockSyncSnapshot = {
      sampleCount: activeConn.clockSamples.length,
      offsetUs: best.offsetUs,
      minRttUs: best.rttUs,
      lastSyncedAtMs: Date.now()
    };
    this.clockSnapshots.set(deviceId, snapshot);
    if (activeConn.clockSamples.length >= maxClockSamples && !activeConn.clockTimerSlowed) {
      // 样本已收敛：降低同步频率为低功耗巡检，避免后台持续高频收发
      activeConn.clockTimerSlowed = true;
      if (activeConn.clockTimer >= 0) {
        clearInterval(activeConn.clockTimer);
        activeConn.clockTimer = -1;
      }
      activeConn.clockTimer = setInterval(() => {
        this.sendClockSync(activeConn);
      }, clockSyncConvergedIntervalMs);
    }
    const offsetShifted: boolean = previous === undefined ||
      Math.abs(best.offsetUs - previous.offsetUs) > 1000;
    if (this.online.get(deviceId) === true &&
      (activeConn.clockSamples.length < maxClockSamples || offsetShifted)) {
      // 样本未收敛或最佳偏移显著变化时才通知，避免后台无谓触发全局 UI 重绘
      this.notifyOnline(deviceId, true);
      if (this.remotePresencePageMounted && this.remotePresenceDeviceId === deviceId &&
        this.remotePresenceAppInForeground) {
        this.sendRemotePresence(deviceId, true);
      }
    }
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
    if (frame.type === 'hello') {
      this.handleHelloFrame(deviceId, frame, activeConn).catch(() => {
      });
      return;
    }
    if (activeConn === undefined) {
      return;
    }
    if (!activeConn.authenticated) {
      // 服务端会在发送 hello 后紧随下发 remote_control_state 等状态帧；
      // 在异步验签完成前先暂存帧并在验签通过后按序回放，避免切后台重连或冷启重连时丢帧。
      if (activeConn.pendingFramesBeforeAuth.length < maxPendingFramesBeforeAuth) {
        activeConn.pendingFramesBeforeAuth.push(frame);
      }
      return;
    }
    this.dispatchAuthenticatedFrame(deviceId, activeConn, frame);
  }

  private dispatchAuthenticatedFrame(deviceId: string, activeConn: ControlConnection,
    frame: ControlInboundFrame): void {
    if (frame.type === 'pong') {
      return;
    }
    if (frame.type === 'remote_control_state') {
      this.handleRemoteControlStateFrame(deviceId, frame);
      return;
    }
    if (frame.type === 'clock.sync.ack') {
      this.handleClockSyncAck(deviceId, frame, activeConn);
      return;
    }
    if (frame.type === 'offer_changed' || frame.type === 'message.new') {
      const context = this.context;
      if (context !== undefined) {
        this.processRealtimeEvent(context, deviceId, frame).catch(() => {
        });
      } else if (frame.type === 'offer_changed') {
        this.handleOfferChangedFrame(deviceId, this.mergeFramePayload(frame));
      }
      return;
    }
    if (frame.type === 'preferences') {
      this.handlePreferencesFrame(frame).catch(() => {
      });
    } else if (frame.type === 'revoked') {
      if (typeof frame.deviceId === 'string' && frame.deviceId.length > 0 && frame.deviceId !== deviceId) {
        return;
      }
      this.manuallyDisconnected.delete(deviceId);
      this.recentEventIdsByDevice.delete(deviceId);
      invalidateSessionToken(deviceId);
      const targetConn = this.connections.get(deviceId);
      if (targetConn !== undefined) {
        if (targetConn.pairingSnapshot !== undefined) {
          evictTrustedSession(targetConn.pairingSnapshot);
        }
        this.teardown(targetConn, true, true);
        targetConn.socket.close({ code: 1000, reason: 'revoked' }).catch(() => {
        });
      } else {
        this.notifyOnline(deviceId, false);
        this.resetRemoteControlState(deviceId);
      }
      if (this.context !== undefined) {
        const ctx = this.context;
        resetDeviceEventCursorOnly(ctx, deviceId).catch(() => {
        });
        markPairedComputerNeedsRepairing(ctx, deviceId, true).catch(() => {
        }).finally(() => {
          this.notifyRevoked(deviceId);
        });
      } else {
        this.notifyRevoked(deviceId);
      }
    } else if (frame.type === 'disconnect') {
      if (typeof frame.deviceId === 'string' && frame.deviceId.length > 0 && frame.deviceId !== deviceId) {
        return;
      }
      this.manuallyDisconnected.add(deviceId);
      const targetConn = this.connections.get(deviceId);
      if (targetConn !== undefined) {
        if (targetConn.pairingSnapshot !== undefined) {
          evictTrustedSession(targetConn.pairingSnapshot);
        }
        this.teardown(targetConn);
        targetConn.socket.close({ code: 1000, reason: 'peer disconnect' }).catch(() => {
        });
      } else {
        this.notifyOnline(deviceId, false);
        this.resetRemoteControlState(deviceId);
      }
    }
  }

  private async handleHelloFrame(deviceId: string, frame: ControlInboundFrame,
    activeConn: ControlConnection | undefined): Promise<void> {
    if (activeConn === undefined) {
      return;
    }
    if (!activeConn.authenticated) {
      const ok: boolean = await verifyWsHelloServerProof(activeConn.expectedPin, deviceId,
        activeConn.clientNonce, activeConn.serverNonce, frame.serverPublicKey, frame.serverProof)
        .catch((): boolean => false);
      // 异步验签期间连接可能已断开、被替换或已完成重复 hello 认证，必须立即终止避免重复建定时器。
      if (activeConn.closed || activeConn.authenticated || this.connections.get(deviceId) !== activeConn) {
        return;
      }
      if (!ok) {
        hilog.warn(0x0000, 'HclControl', 'hello_server_proof_failed device=%{public}s', deviceId);
        const failCb = activeConn.onAuthFailed;
        this.teardown(activeConn, true, true);
        activeConn.socket.close({ code: 1008, reason: 'pin proof failed' }).catch(() => {
        });
        if (failCb !== undefined) {
          failCb();
        }
        return;
      }
      activeConn.authenticated = true;
      if (typeof frame.deviceName === 'string' && frame.deviceName.length > 0) {
        activeConn.deviceName = frame.deviceName;
      }
      const queuedFrames: ControlInboundFrame[] = activeConn.pendingFramesBeforeAuth.splice(0);
      for (let index = 0; index < queuedFrames.length; index++) {
        if (activeConn.closed || this.connections.get(deviceId) !== activeConn) {
          break;
        }
        this.dispatchAuthenticatedFrame(deviceId, activeConn, queuedFrames[index]);
      }
      if (activeConn.closed || this.connections.get(deviceId) !== activeConn) {
        return;
      }
      this.notifyOnline(deviceId, true);
      if (this.remotePresencePageMounted && this.remotePresenceDeviceId === deviceId &&
        this.remotePresenceAppInForeground) {
        this.sendRemotePresence(deviceId, true);
      }
      if (activeConn.pingTimer < 0) {
        activeConn.pingTimer = setInterval(() => {
          this.sendPing(activeConn);
        }, pingIntervalMs);
      }
      this.notifyOnlineTransition(deviceId, activeConn.deviceName, true, activeConn.isAutoConnect);
      this.sendClockSync(activeConn);
      if (activeConn.clockTimer < 0) {
        activeConn.clockTimer = setInterval(() => {
          this.sendClockSync(activeConn);
        }, clockSyncIntervalMs);
      }
      const syncContext = this.context;
      if (syncContext !== undefined) {
        this.enqueueDeviceInboundWork(deviceId, async () => {
          if (typeof frame.serverEpoch === 'string' && frame.serverEpoch.length > 0) {
            const changed = await syncServerEpoch(syncContext, deviceId, frame.serverEpoch);
            if (changed) {
              this.recentEventIdsByDevice.delete(deviceId);
            }
          }
          await this.syncMissedEventsOnConnect(syncContext, deviceId,
            typeof frame.latestSeq === 'number' ? frame.latestSeq : 0);
        });
        flushPendingMessages(syncContext, deviceId).catch(() => {
        });
      }
      if (activeConn.onAuthenticated !== undefined) {
        activeConn.onAuthenticated();
      }
    }
    const context = this.context;
    if (context === undefined) {
      return;
    }
    const hasName = typeof frame.deviceName === 'string';
    const hasServerId = typeof frame.serverId === 'string';
    if (!hasName && !hasServerId) {
      return;
    }
    if (typeof frame.deviceName === 'string' && frame.deviceName.length > 0) {
      activeConn.deviceName = frame.deviceName;
    }
    updatePairedComputerMeta(context, deviceId,
      typeof frame.deviceName === 'string' ? frame.deviceName : '',
      typeof frame.serverId === 'string' ? frame.serverId : '', Date.now()).catch(() => {
    });
  }

  private handleOfferChangedFrame(deviceId: string, payload: ControlEventPayload): void {
    const activeConn = this.connections.get(deviceId);
    const notice: ControlOfferNotice = {
      deviceId: deviceId,
      deviceName: activeConn !== undefined && activeConn.deviceName.length > 0 ?
        activeConn.deviceName : 'Windows 电脑',
      active: payload.active === true,
      offerId: typeof payload.offerId === 'string' ? payload.offerId : '',
      fileName: typeof payload.fileName === 'string' ? payload.fileName : '',
      size: typeof payload.size === 'number' ? payload.size : 0,
      queueIndex: typeof payload.queueIndex === 'number' && payload.queueIndex > 0 ? payload.queueIndex : undefined,
      queueTotal: typeof payload.queueTotal === 'number' && payload.queueTotal > 0 ? payload.queueTotal : undefined
    };
    const listeners = this.offerChangedListeners.slice();
    for (let index = 0; index < listeners.length; index++) {
      listeners[index](notice);
    }
  }

  private mergeFramePayload(frame: ControlInboundFrame): ControlEventPayload {
    const base: ControlEventPayload = frame.payload !== undefined ? frame.payload : emptyEventPayload;
    const payload: ControlEventPayload = {
      active: base.active !== undefined ? base.active : frame.active,
      offerId: base.offerId !== undefined ? base.offerId : frame.offerId,
      fileName: base.fileName !== undefined ? base.fileName : frame.fileName,
      size: base.size !== undefined ? base.size : frame.size,
      queueIndex: base.queueIndex !== undefined ? base.queueIndex : frame.queueIndex,
      queueTotal: base.queueTotal !== undefined ? base.queueTotal : frame.queueTotal,
      messageId: base.messageId,
      kind: base.kind,
      title: base.title,
      content: base.content,
      createdAtMs: base.createdAtMs,
      senderName: base.senderName
    };
    return payload;
  }

  private async processRealtimeEvent(context: common.Context, deviceId: string,
    frame: ControlInboundFrame): Promise<void> {
    const eventId: string = typeof frame.id === 'string' ? frame.id : '';
    const eventSeq: number = typeof frame.seq === 'number' ? frame.seq : 0;
    await this.enqueueDeviceInboundWork(deviceId, async () => {
      await this.processServerEvent(context, deviceId, frame.type, eventId, eventSeq,
        this.mergeFramePayload(frame), true);
    });
  }

  private async processServerEvent(context: common.Context, deviceId: string, eventType: string,
    eventId: string, eventSeq: number, payload: ControlEventPayload,
    isRealtime: boolean = false): Promise<void> {
    const messageId: string = typeof payload.messageId === 'string' ? payload.messageId : '';
    if (eventId.length > 0) {
      const memory: string[] | undefined = this.recentEventIdsByDevice.get(deviceId);
      const seenInMemory: boolean = memory !== undefined && memory.indexOf(eventId) >= 0;
      const seen: boolean = seenInMemory ? true : await hasEventIdSeen(context, deviceId, eventId);
      if (seen) {
        if (eventType === 'message.new' && messageId.length > 0) {
          this.sendMessageAck(deviceId, messageId, eventSeq);
        }
        await this.advanceEventCursor(context, deviceId, eventSeq, isRealtime);
        return;
      }
    }
    if (eventType === 'offer_changed') {
      this.handleOfferChangedFrame(deviceId, payload);
    } else if (eventType === 'message.new') {
      await this.handleMessageNewEvent(context, deviceId, payload, eventSeq, isRealtime);
    }
    if (eventId.length > 0) {
      await markEventIdSeen(context, deviceId, eventId);
      this.rememberRecentEventId(deviceId, eventId);
    }
    await this.advanceEventCursor(context, deviceId, eventSeq, isRealtime);
    if (eventType === 'message.new' && messageId.length > 0) {
      this.sendMessageAck(deviceId, messageId, eventSeq);
    }
  }

  private async handleMessageNewEvent(context: common.Context, deviceId: string,
    payload: ControlEventPayload, eventSeq: number, isRealtime: boolean = false): Promise<void> {
    const messageId: string = typeof payload.messageId === 'string' ? payload.messageId : '';
    const content: string = typeof payload.content === 'string' ? payload.content : '';
    if (messageId.length === 0 || content.length === 0) {
      return;
    }
    const kind: MessageContentKind = payload.kind === 'link' ? 'link' : 'text';
    const title: string = typeof payload.title === 'string' ? payload.title : '';
    const createdAtMs: number = typeof payload.createdAtMs === 'number' ? payload.createdAtMs : Date.now();
    const namedConn = this.connections.get(deviceId);
    const senderName: string = typeof payload.senderName === 'string' && payload.senderName.length > 0 ?
      payload.senderName :
      (namedConn !== undefined && namedConn.deviceName.length > 0 ? namedConn.deviceName : 'Windows 电脑');
    const msg: InboundComputerMessage = {
      messageId: messageId,
      deviceId: deviceId,
      deviceName: senderName,
      kind: kind,
      title: title,
      content: content,
      createdAtMs: createdAtMs,
      seq: eventSeq
    };
    await recordInboundComputerMessage(context, msg, isRealtime);
  }

  private sendMessageAck(deviceId: string, messageId: string, eventSeq: number): void {
    const ackConn = this.connections.get(deviceId);
    if (ackConn !== undefined && ackConn.authenticated && !ackConn.closed) {
      const ack: ControlMessageAckFrame = { type: 'message.ack', messageId: messageId, seq: eventSeq };
      ackConn.socket.send(JSON.stringify(ack)).catch(() => {
      });
    }
  }

  private async advanceEventCursor(context: common.Context, deviceId: string, seq: number,
    isRealtime: boolean = false): Promise<void> {
    if (seq <= 0) {
      return;
    }
    // 离线事件补拉尚未完整收敛时，禁止实时事件将持久化游标前推越过缺口，防止历史离线消息永久丢失。
    if (isRealtime && this.incompleteEventSyncDevices.has(deviceId)) {
      return;
    }
    await saveLastEventSeq(context, deviceId, seq);
  }

  private rememberRecentEventId(deviceId: string, eventId: string): void {
    let memory: string[] | undefined = this.recentEventIdsByDevice.get(deviceId);
    if (memory === undefined) {
      memory = [];
      this.recentEventIdsByDevice.set(deviceId, memory);
    }
    if (memory.indexOf(eventId) < 0) {
      memory.push(eventId);
    }
    while (memory.length > maxMemoryEventIds) {
      memory.shift();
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

  private clearEventSyncRetryTimer(deviceId: string): void {
    const existing = this.eventSyncRetryTimers.get(deviceId);
    if (existing !== undefined && existing >= 0) {
      clearTimeout(existing);
    }
    this.eventSyncRetryTimers.delete(deviceId);
  }

  private scheduleEventSyncRetry(context: common.Context, deviceId: string): void {
    if (this.backgroundSuspended || !this.isComputerOnline(deviceId)) {
      return;
    }
    const retries = this.eventSyncRetryCount.get(deviceId) ?? 0;
    if (retries >= 3) {
      return;
    }
    this.eventSyncRetryCount.set(deviceId, retries + 1);
    this.clearEventSyncRetryTimer(deviceId);
    const timer = setTimeout(() => {
      this.eventSyncRetryTimers.delete(deviceId);
      if (this.backgroundSuspended || !this.isComputerOnline(deviceId)) {
        return;
      }
      this.enqueueDeviceInboundWork(deviceId, async () => {
        // 重试时传入 0 避免用过期的 helloLatestSeq 误判服务重启而把游标归零（纪元轮换仍由 parsed.serverEpoch 精确处理）。
        await this.syncMissedEventsOnConnect(context, deviceId, 0);
      });
    }, 5000);
    this.eventSyncRetryTimers.set(deviceId, timer);
  }

  private async syncMissedEventsOnConnect(context: common.Context, deviceId: string,
    helloLatestSeq: number): Promise<void> {
    if (this.eventSyncingDevices.has(deviceId)) {
      return;
    }
    this.clearEventSyncRetryTimer(deviceId);
    this.eventSyncingDevices.add(deviceId);
    this.incompleteEventSyncDevices.add(deviceId);
    let completed = false;
    let unrecoverable = false;
    try {
      const pairing: StoredPairing | undefined = await loadStoredPairingByDevice(deviceId);
      if (pairing === undefined) {
        unrecoverable = true;
        return;
      }
      let cursor: number = await loadLastEventSeq(context, deviceId);
      if (helloLatestSeq > 0 && cursor > helloLatestSeq) {
        // 服务端重启后事件序号会从 1 重新编号：本地游标越过新序列时归零重拉，避免漏掉新事件
        cursor = 0;
        await this.resetEventCursorToZero(context, deviceId).catch(() => {
        });
      }
      for (let page = 0; page < 32; page++) {
        let response: PairedResponse;
        try {
          response = await pairedTransferRequest(pairing, http.RequestMethod.GET,
            '/v1/events?after=' + String(cursor) + '&limit=100', undefined, 6000, 0);
        } catch (err) {
          hilog.warn(0x0000, 'HclControl', 'events_sync_network_failed device=%{public}s cursor=%{public}d err=%{public}s',
            deviceId, cursor, String(err));
          return;
        }
        if (response.responseCode === 401 || response.responseCode === 403) {
          hilog.warn(0x0000, 'HclControl', 'events_sync_unauthorized device=%{public}s code=%{public}d',
            deviceId, response.responseCode);
          unrecoverable = true;
          return;
        }
        if (response.responseCode !== 200 || typeof response.result !== 'string') {
          hilog.warn(0x0000, 'HclControl', 'events_sync_http_failed device=%{public}s code=%{public}d',
            deviceId, response.responseCode);
          return;
        }
        let parsed: EventsQueryResponse | null = null;
        try {
          parsed = JSON.parse(response.result) as EventsQueryResponse | null;
        } catch (_) {
          return;
        }
        if (parsed === null || parsed.events === undefined || !Array.isArray(parsed.events)) {
          return;
        }
        if (typeof parsed.serverEpoch === 'string' && parsed.serverEpoch.length > 0) {
          const epochChanged: boolean = await syncServerEpoch(context, deviceId, parsed.serverEpoch);
          if (epochChanged) {
            this.recentEventIdsByDevice.delete(deviceId);
            if (cursor > 0) {
              cursor = 0;
              continue;
            }
          }
        }
        const events: ServerEventItem[] = parsed.events;
        const latestSeq: number = typeof parsed.latestSeq === 'number' ? parsed.latestSeq : cursor;
        for (let index = 0; index < events.length; index++) {
          const item: ServerEventItem = events[index];
          const itemPayload: ControlEventPayload = item.payload !== undefined ? item.payload : emptyEventPayload;
          await this.processServerEvent(context, deviceId,
            typeof item.type === 'string' ? item.type : '',
            typeof item.id === 'string' ? item.id : '',
            typeof item.seq === 'number' ? item.seq : 0, itemPayload, false);
          if (typeof item.seq === 'number' && item.seq > cursor) {
            cursor = item.seq;
          }
        }
        if (events.length === 0) {
          completed = true;
          return;
        }
        if (parsed.hasMore === true) {
          continue;
        }
        if (parsed.hasMore === false ||
          (parsed.hasMore === undefined && (events.length < 100 || cursor >= latestSeq))) {
          completed = true;
          return;
        }
      }
    } finally {
      this.eventSyncingDevices.delete(deviceId);
      if (completed || unrecoverable) {
        this.incompleteEventSyncDevices.delete(deviceId);
        this.eventSyncRetryCount.delete(deviceId);
      } else {
        this.scheduleEventSyncRetry(context, deviceId);
      }
    }
  }

  private async resetEventCursorToZero(context: common.Context, deviceId: string): Promise<void> {
    const options: preferences.Options = { name: messageEventsPrefName };
    const store: preferences.Preferences = await preferences.getPreferences(context, options);
    await store.put(lastEventSeqKeyPrefix + deviceId, 0);
    await store.flush();
  }

  private teardown(connection: ControlConnection, suppressTransition: boolean = false,
    suppressReconnect: boolean = false): void {
    if (connection.closed) {
      return;
    }
    connection.closed = true;
    connection.pendingFramesBeforeAuth = [];
    if (connection.pingTimer >= 0) {
      clearInterval(connection.pingTimer);
      connection.pingTimer = -1;
    }
    if (connection.clockTimer >= 0) {
      clearInterval(connection.clockTimer);
      connection.clockTimer = -1;
    }
    const current = this.connections.get(connection.deviceId);
    if (current === connection) {
      this.connections.delete(connection.deviceId);
      this.clearEventSyncRetryTimer(connection.deviceId);
      this.eventSyncRetryCount.delete(connection.deviceId);
      const wasOnline = this.online.get(connection.deviceId) === true;
      this.notifyOnline(connection.deviceId, false);
      this.resetRemoteControlState(connection.deviceId);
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
      if (markManual && deviceId.length > 0) {
        loadStoredPairingByDevice(deviceId).then((pairing: StoredPairing | undefined) => {
          if (pairing !== undefined && this.manuallyDisconnected.has(deviceId)) {
            evictTrustedSession(pairing);
          }
        }).catch(() => {
        });
      }
      this.notifyOnline(deviceId, false);
      return;
    }
    if (connection.pairingSnapshot !== undefined) {
      evictTrustedSession(connection.pairingSnapshot);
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
    closeAllTrustedSessions();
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
      // 按 HarmonyOS NetworkKit 规范：必须先订阅 netAvailable 回调，再调用 register()，否则可能漏接初始可用事件。
      netConn.on('netAvailable', () => {
        if (!this.backgroundSuspended && this.context !== undefined) {
          this.backoffMs = minBackoffMs;
          this.applyAutoConnectPolicy(this.context).catch(() => {
          });
        }
      });
      netConn.register((err: BusinessError) => {
        if (err !== undefined && err !== null && err.code !== 0) {
          hilog.warn(0x0000, 'HclControl', 'net_watcher_register_failed code=%{public}d msg=%{public}s',
            err.code, err.message);
          if (this.netConn === netConn) {
            this.netWatcherRegistered = false;
            this.netConn = undefined;
          }
        }
      });
      this.netConn = netConn;
      this.netWatcherRegistered = true;
    } catch (err) {
      hilog.warn(0x0000, 'HclControl', 'net_watcher_init_failed err=%{public}s', String(err));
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
    candidatePort: string, autoConnectAfter: boolean = true, isAutoConnect: boolean = false): Promise<boolean> {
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
      credential: stored.credential,
      privateKey: stored.privateKey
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
      if (!isAutoConnect || (!this.backgroundSuspended && !this.manuallyDisconnected.has(deviceId))) {
        await this.connectComputerDetailed(context, deviceId, isAutoConnect);
      }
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
    const mode: AutoConnectMode = await loadAutoConnectMode(this.context);
    const shouldAutoConnect: boolean = !this.backgroundSuspended &&
      !this.manuallyDisconnected.has(record.deviceId) &&
      (mode === 'allPaired' || (mode === 'defaultOnly' && record.isDefault));
    const portText = String(httpsPort);
    if (record.address === remoteAddress && record.port === portText) {
      if (shouldAutoConnect) {
        this.backoffMs = minBackoffMs;
        await this.applyAutoConnectPolicy(this.context);
      }
      return;
    }
    await this.tryUpdateComputerEndpoint(this.context, record.deviceId, remoteAddress, portText,
      shouldAutoConnect, true);
  }

  async connectByServerWake(serverId: string, remoteAddress: string, httpsPort: number): Promise<void> {
    if (this.context === undefined || this.backgroundSuspended) {
      return;
    }
    const records: PairedComputerRecord[] = await loadPairedComputerRecords(this.context);
    let matched: PairedComputerRecord | undefined = undefined;
    for (let index = 0; index < records.length; index++) {
      const record = records[index];
      if (serverId.length > 0 && record.serverId.length > 0) {
        if (record.serverId === serverId) {
          matched = record;
          break;
        }
      } else if (record.address === remoteAddress && record.port === String(httpsPort)) {
        matched = record;
        break;
      }
    }
    if (matched === undefined || matched.needsRepairing === true) {
      return;
    }
    const now = Date.now();
    const lastWake = this.lastWakeMs.get(matched.deviceId);
    if (lastWake !== undefined && now - lastWake < 5000) {
      return;
    }
    this.lastWakeMs.set(matched.deviceId, now);
    if (!this.isComputerOnline(matched.deviceId) && !this.connecting.has(matched.deviceId)) {
      // 对端显式发起连接请求（仍仅回连本地已保存地址并执行 SPKI 钉扎与双向签验，不受手动断开抑制拦截）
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
