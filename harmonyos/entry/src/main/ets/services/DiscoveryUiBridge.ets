/**
 * 发现与控制 UI 门面。
 * 职责：为 ArkUI 视图统筹 DeviceSettingsStore、LanDiscoveryManager、PairRequestClient 与 ControlChannelManager。
 * 并发：缓存已配对服务端 ID 与端点集合，订阅控制事件后统一通知视图刷新。
 * 生命周期：连接/吊销/分享事件经监听器分发横幅提示，视图订阅与退订成对管理。
 * 安全边界：仅暴露经过校验的操作结果，端点变更与删除均走底层认证流程。
 */
import { common } from '@kit.AbilityKit';
import { pasteboard } from '@kit.BasicServicesKit';
import { http } from '@kit.NetworkKit';
import { hilog } from '@kit.PerformanceAnalysisKit';
import {
  AppThemeMode,
  isAutoCopyForegroundTextLoaded,
  loadAppThemeMode,
  loadAutoConnectMode,
  loadAutoCopyForegroundText,
  loadAutoScanEnabled,
  loadAutoSendClipboardOnForeground,
  loadBackgroundKeepAliveEnabled,
  loadHapticsEnabled,
  loadLastPasteboardChangeCount,
  loadOrCreateClientInstanceId,
  loadPairedComputerRecords,
  PairedComputerRecord,
  peekAutoCopyForegroundText,
  peekBackgroundKeepAliveEnabled,
  peekLastSelfWrittenPasteboardText,
  recordSelfWrittenPasteboard,
  removePairedComputerRecord,
  saveAppThemeMode,
  saveAutoConnectMode,
  saveAutoCopyForegroundText,
  saveAutoScanEnabled,
  saveAutoSendClipboardOnForeground,
  saveBackgroundKeepAliveEnabled,
  saveHapticsEnabled,
  saveLastPasteboardChangeCount,
  setDefaultPairedComputer
} from '../discovery/DeviceSettingsStore';
import {
  DiscoveredComputerInfo,
  discoverNearbyComputers,
  setConnectWakeHandler,
  setEndpointHintHandler,
  stopPhoneDiscoveryResponder,
  syncPhoneDiscoveryResponder
} from '../discovery/LanDiscoveryManager';
import {
  cancelPairRequest,
  DiscoverHostInfo,
  discardPendingPairKey,
  fetchDiscoverInfo,
  finalizeConfirmedPairRequest,
  localPhoneDisplayName,
  pollPairRequestOnce,
  submitPairRequest
} from '../discovery/PairRequestClient';
import { ClockSyncSnapshot, ConnectOutcome, ControlOfferNotice, controlChannelManager } from '../discovery/ControlChannelManager';
import {
  classifyTextOrLink,
  InboundComputerMessage,
  maxMessageUtf8Bytes,
  resetDeviceEventSync,
  sendOrQueueMessage,
  subscribeInboundMessages,
  utf8ByteLength
} from '../messages/MessageClient';
import { loadPairingSummary, loadStoredPairingByDevice, removeStoredPairingByDevice } from '../pairing/PairingAsset';
import { pairedTransferRequest } from '../pairing/PairingConnection';
import {
  isAbilityInBackground,
  isMultiDeviceKeepAliveRunning,
  publishIncomingArrivalBanner,
  registerContinuousTaskCancelHandler,
  setMultiDeviceKeepAlive
} from './BackgroundTransferService';
import { syncWidgetCards } from './FormSyncService';
import { registerHapticSystemDisabledHandler } from './HapticsService';

export type AutoConnectMode = 'never' | 'defaultOnly' | 'allPaired';
export { AppThemeMode };

export interface TargetComputerSummary {
  hasPairing: boolean;
  deviceId: string;
  deviceName: string;
  endpoint: string;
  isOnline: boolean;
  isDefault: boolean;
  needsRepairing: boolean;
}

export type ActionModalTargetRoute = 'ReceiveShare' | 'SendConfirm' | 'DevicesTab';

export interface ActionModalPrompt {
  visible: boolean;
  title: string;
  detail: string;
  confirmLabel: string;
  targetRoute: ActionModalTargetRoute;
}

export type ActionModalPromptCallback = (prompt: ActionModalPrompt) => void;

export interface NearbyComputerItem {
  instanceId: string;
  serverId?: string;
  deviceName: string;
  address: string;
  port: number;
  isPaired: boolean;
}

export interface PairedComputerItem {
  deviceId: string;
  serverId?: string;
  deviceName: string;
  endpoint: string;
  isDefault: boolean;
  isOnline: boolean;
  lastSeenText: string;
  needsRepairing: boolean;
}

export interface OutgoingPairRequestState {
  active: boolean;
  targetName: string;
  targetEndpoint: string;
  verificationCode: string;
  statusText: string;
  isError: boolean;
  requestId: string;
  targetInstanceId: string;
  pollToken: string;
  userConfirmedCode: boolean;
  peerApproved: boolean;
  approvedDeviceId: string;
  approvedCredential: string;
}

export interface DiscoveryPreferences {
  autoScanEnabled: boolean;
  autoConnectMode: AutoConnectMode;
}

export interface ScanComputersResult {
  computers: NearbyComputerItem[];
  statusText: string;
  isError: boolean;
}

export interface DiscoveryActionResult {
  success: boolean;
  statusText: string;
  isError: boolean;
  wasRevoked?: boolean;
}

export type ConnectionNoticeKind = 'online_auto' | 'online_manual' | 'offline' | 'revoked';

export type ConnectionNoticeCallback = (kind: ConnectionNoticeKind, message: string) => void;

export interface ForegroundClipboardPrompt {
  visible: boolean;
  targetDeviceId: string;
  targetDeviceName: string;
  changeCount: number;
  isDefaultTarget?: boolean;
}

export type ForegroundClipboardPromptCallback = (prompt: ForegroundClipboardPrompt) => void;

export type ClipboardToastCallback = (message: string) => void;

type ControlEventCallback = () => void;

const discoveredHosts: Map<string, DiscoverHostInfo> = new Map<string, DiscoverHostInfo>();
const cachedPairedServerIds: Set<string> = new Set<string>();
const cachedPairedEndpoints: Set<string> = new Set<string>();
const controlEventListeners: ControlEventCallback[] = [];
let controlEventsBound: boolean = false;

const connectionNoticeListeners: ConnectionNoticeCallback[] = [];
let connectionTransitionsBound: boolean = false;
let connectionRevokedBound: boolean = false;
let cachedAppContext: common.Context | undefined = undefined;

const clipboardPromptListeners: ForegroundClipboardPromptCallback[] = [];
let currentClipboardPrompt: ForegroundClipboardPrompt = { visible: false, targetDeviceId: '', targetDeviceName: '', changeCount: 0 };
let awaitingOnlineForForegroundClipboard: boolean = false;
let checkingForegroundClipboard: boolean = false;
let clipboardOnlineHookBound: boolean = false;
let focusRetryTimer: number = -1;
let clipboardQuickSendInFlight: boolean = false;

export function clearForegroundClipboardTimers(): void {
  awaitingOnlineForForegroundClipboard = false;
  clearFocusRetryTimer();
}

function isLikelySensitiveClipboardText(text: string): boolean {
  const trimmed: string = text.trim();
  if (trimmed.length === 0) {
    return false;
  }
  // 常见验证码、口令、私钥与 API 令牌特征（仅作本地安全提醒过滤，绝不记录明文）。
  if (/(验证码|动态码|校验码|安全码|一次性密码|口令|密码|密钥|私钥|银行卡|信用卡|\botp\b|\b2fa\b|\bverification\s*code\b|\bone[- ]time\b|\bpassword\b|\bpasswd\b|\bcvv\b)/i.test(trimmed)) {
    return true;
  }
  if (/(-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----|\bBearer\s+[A-Za-z0-9\-._~+/]+=*|\bBasic\s+[A-Za-z0-9+/]{12,}=*|\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}|\bsk[-_](?:live_|test_)?[A-Za-z0-9]{16,}|\bgh[pousr]_[A-Za-z0-9]{20,}|\bxox[baprs]-[A-Za-z0-9-]{16,}|\bAIza[0-9A-Za-z\-_]{20,}|\bAKIA[0-9A-Z]{16}\b)/i.test(trimmed)) {
    return true;
  }
  if (/^\d{4,8}$/.test(trimmed) || /^\d{3}[ -]\d{3}$/.test(trimmed) || /\b\d{4}[ -]?\d{4}[ -]?\d{4}[ -]?\d{4}\b/.test(trimmed)) {
    return true;
  }
  return false;
}

function extractSafeClipboardText(pasteData: pasteboard.PasteData): string {
  const primaryText: string = pasteData.getPrimaryText() ?? '';
  if (primaryText.trim().length > 0) {
    return primaryText;
  }
  const primaryUri: string = pasteData.getPrimaryUri() ?? '';
  const trimmedUri: string = primaryUri.trim();
  const lowerUri: string = trimmedUri.toLowerCase();
  // 仅允许 http/https 链接回退，拒绝把本地 file:// 或 datashare:// 路径作为文本发送。
  if (lowerUri.startsWith('http://') || lowerUri.startsWith('https://')) {
    return trimmedUri;
  }
  return '';
}

function clearFocusRetryTimer(): void {
  if (focusRetryTimer >= 0) {
    clearTimeout(focusRetryTimer);
    focusRetryTimer = -1;
  }
}

function ensureClipboardOnlineHookBound(): void {
  if (clipboardOnlineHookBound) {
    return;
  }
  clipboardOnlineHookBound = true;
  controlChannelManager().onOnlineChanged((_deviceId: string, online: boolean) => {
    if (online && cachedAppContext !== undefined && !isAbilityInBackground()) {
      checkForegroundClipboardRelay(cachedAppContext, false).catch(() => {});
    }
  });
}

function dispatchClipboardPrompt(prompt: ForegroundClipboardPrompt): void {
  currentClipboardPrompt = prompt;
  for (let i = 0; i < clipboardPromptListeners.length; i++) {
    clipboardPromptListeners[i](prompt);
  }
}

export function subscribeForegroundClipboardPrompt(cb: ForegroundClipboardPromptCallback): void {
  if (clipboardPromptListeners.indexOf(cb) < 0) {
    clipboardPromptListeners.push(cb);
  }
  if (currentClipboardPrompt.visible) {
    cb(currentClipboardPrompt);
  }
}

export function unsubscribeForegroundClipboardPrompt(cb: ForegroundClipboardPromptCallback): void {
  const index: number = clipboardPromptListeners.indexOf(cb);
  if (index >= 0) {
    clipboardPromptListeners.splice(index, 1);
  }
}

const clipboardToastListeners: ClipboardToastCallback[] = [];
const actionModalListeners: ActionModalPromptCallback[] = [];
let currentActionModal: ActionModalPrompt = {
  visible: false,
  title: '',
  detail: '',
  confirmLabel: '',
  targetRoute: 'ReceiveShare'
};

function dispatchActionModalPrompt(prompt: ActionModalPrompt): void {
  currentActionModal = prompt;
  for (let i = 0; i < actionModalListeners.length; i++) {
    actionModalListeners[i](prompt);
  }
}

export function subscribeActionModalPrompt(cb: ActionModalPromptCallback): void {
  if (actionModalListeners.indexOf(cb) < 0) {
    actionModalListeners.push(cb);
  }
  if (currentActionModal.visible) {
    cb(currentActionModal);
  }
}

export function unsubscribeActionModalPrompt(cb: ActionModalPromptCallback): void {
  const index: number = actionModalListeners.indexOf(cb);
  if (index >= 0) {
    actionModalListeners.splice(index, 1);
  }
}

export function dismissActionModalPrompt(): void {
  dispatchActionModalPrompt({
    visible: false,
    title: '',
    detail: '',
    confirmLabel: '',
    targetRoute: 'ReceiveShare'
  });
}

function dispatchClipboardToast(message: string): void {
  for (let i = 0; i < clipboardToastListeners.length; i++) {
    clipboardToastListeners[i](message);
  }
}

export function subscribeClipboardToast(cb: ClipboardToastCallback): void {
  if (clipboardToastListeners.indexOf(cb) < 0) {
    clipboardToastListeners.push(cb);
  }
}

export function unsubscribeClipboardToast(cb: ClipboardToastCallback): void {
  const index: number = clipboardToastListeners.indexOf(cb);
  if (index >= 0) {
    clipboardToastListeners.splice(index, 1);
  }
}

function ensureWakeHandlerBound(): void {
  setConnectWakeHandler((serverId: string, address: string, httpsPort: number) => {
    controlChannelManager().connectByServerWake(serverId, address, httpsPort).catch(() => {});
  });
  setEndpointHintHandler((serverId: string, address: string, httpsPort: number) => {
    controlChannelManager().handlePeerEndpointHint(serverId, address, httpsPort).catch(() => {});
  });
}

const onlineTransitionListener = (deviceId: string, deviceName: string, online: boolean, isAuto: boolean): void => {
  if (online) {
    if (isAuto) {
      dispatchConnectionNotice('online_auto', '已自动连接电脑：' + deviceName);
    } else {
      dispatchConnectionNotice('online_manual', '已连接电脑：' + deviceName);
    }
    return;
  }
  dispatchConnectionNotice('offline', '与电脑的控制连接已断开：' + deviceName);
};

const revokedNoticeListener = (_deviceId: string): void => {
  dispatchActionModalPrompt({
    visible: true,
    title: '电脑端授权凭证已失效',
    detail: '该电脑记录已标记为「需重新配对」，可前往设备列表重新配对或手动删除。',
    confirmLabel: '前往设备页',
    targetRoute: 'DevicesTab'
  });
};

function dispatchConnectionNotice(kind: ConnectionNoticeKind, message: string): void {
  for (let index = 0; index < connectionNoticeListeners.length; index++) {
    connectionNoticeListeners[index](kind, message);
  }
}

function syncCachedPairedSets(records: PairedComputerRecord[]): void {
  cachedPairedServerIds.clear();
  cachedPairedEndpoints.clear();
  for (let index = 0; index < records.length; index++) {
    const record = records[index];
    if (record.needsRepairing === true) {
      continue;
    }
    if (record.serverId.length > 0) {
      cachedPairedServerIds.add(record.serverId);
    } else {
      // 仅对尚未收到 hello 回填 serverId 的扫码配对记录保留端点去重，避免 DHCP IP 复用误杀全新电脑。
      cachedPairedEndpoints.add(record.address + ':' + String(record.port));
    }
  }
}

function normalizeAutoConnectMode(value: string): AutoConnectMode {
  if (value === 'never' || value === 'allPaired' || value === 'defaultOnly') {
    return value;
  }
  return 'defaultOnly';
}

function toAutoConnectMode(mode: string): AutoConnectMode {
  return normalizeAutoConnectMode(mode);
}

function padTwo(value: number): string {
  return value < 10 ? '0' + String(value) : String(value);
}

function formatLastSeen(lastSeenMs: number): string {
  if (lastSeenMs <= 0) {
    return '尚未在此设备上记录最近在线时间';
  }
  const date = new Date(lastSeenMs);
  return '最近在线：' + String(date.getFullYear()) + '-' + padTwo(date.getMonth() + 1) + '-' + padTwo(date.getDate()) +
    ' ' + padTwo(date.getHours()) + ':' + padTwo(date.getMinutes());
}

function recordToPairedItem(record: PairedComputerRecord): PairedComputerItem {
  const online = controlChannelManager().isComputerOnline(record.deviceId);
  return {
    deviceId: record.deviceId,
    serverId: record.serverId,
    deviceName: record.deviceName.length > 0 ? record.deviceName : 'Windows 电脑',
    endpoint: record.address + ':' + record.port,
    isDefault: record.isDefault,
    isOnline: online,
    lastSeenText: online ? '当前已建立控制连接' : formatLastSeen(record.lastSeenMs),
    needsRepairing: record.needsRepairing === true
  };
}

function discoveredToHostInfo(info: DiscoveredComputerInfo): DiscoverHostInfo {
  return {
    address: info.address,
    version: 1,
    serverId: info.serverId,
    deviceName: info.deviceName,
    platform: info.platform,
    httpsPort: info.httpsPort,
    caDer: info.caDer,
    spkiSha256: info.spkiSha256
  };
}

function discoveredToNearbyItem(info: DiscoveredComputerInfo): NearbyComputerItem {
  return {
    instanceId: info.instanceId,
    serverId: info.serverId,
    deviceName: info.deviceName.length > 0 ? info.deviceName : 'Windows 电脑',
    address: info.address,
    port: info.httpsPort,
    isPaired: info.isPaired
  };
}

async function resolveHostInfo(target: NearbyComputerItem): Promise<DiscoverHostInfo> {
  const cached = discoveredHosts.get(target.instanceId);
  if (cached !== undefined && cached.caDer.length > 0 && cached.spkiSha256.length > 0) {
    return cached;
  }
  const fetched = await fetchDiscoverInfo(target.address, target.port);
  discoveredHosts.set(target.instanceId, fetched);
  return fetched;
}

export async function loadDiscoveryPreferences(context: common.Context): Promise<DiscoveryPreferences> {
  cachedAppContext = context;
  try {
    const autoScanEnabled = await loadAutoScanEnabled(context);
    const mode = await loadAutoConnectMode(context);
    return { autoScanEnabled: autoScanEnabled, autoConnectMode: toAutoConnectMode(mode) };
  } catch (_) {
    return { autoScanEnabled: true, autoConnectMode: 'defaultOnly' };
  }
}

export async function saveDiscoveryPreferences(context: common.Context,
  prefs: DiscoveryPreferences): Promise<void> {
  const mode: AutoConnectMode = normalizeAutoConnectMode(prefs.autoConnectMode);
  try {
    await saveAutoScanEnabled(context, prefs.autoScanEnabled);
    await saveAutoConnectMode(context, mode);
  } catch (error) {
    throw new Error('无法保存设备发现设置：' + String(error));
  }
  await controlChannelManager().applyAutoConnectPolicy(context);
  await syncDiscoveryResponder(context);
}

export async function syncDiscoveryResponder(context: common.Context): Promise<void> {
  cachedAppContext = context;
  ensureWakeHandlerBound();
  let autoScanEnabled = true;
  try {
    autoScanEnabled = await loadAutoScanEnabled(context);
  } catch (_) {
    autoScanEnabled = true;
  }
  const knownIps: string[] = [];
  const pairedServerIds: string[] = [];
  try {
    const records = await loadPairedComputerRecords(context);
    for (let index = 0; index < records.length; index++) {
      const address = records[index].address;
      if (address.length > 0 && knownIps.indexOf(address) < 0) {
        knownIps.push(address);
      }
      const serverId = records[index].serverId;
      if (serverId.length > 0 && pairedServerIds.indexOf(serverId) < 0) {
        pairedServerIds.push(serverId);
      }
    }
  } catch (_) {
    knownIps.length = 0;
    pairedServerIds.length = 0;
  }
  const clientId = await loadOrCreateClientInstanceId(context);
  await syncPhoneDiscoveryResponder(autoScanEnabled, knownIps, clientId, pairedServerIds);
}

export function shouldKeepBackgroundReachable(): boolean {
  return peekBackgroundKeepAliveEnabled() && isMultiDeviceKeepAliveRunning();
}

export function stopDiscoveryResponder(force: boolean = false): void {
  if (!force && shouldKeepBackgroundReachable()) {
    return;
  }
  stopPhoneDiscoveryResponder();
}

export async function loadPairedComputers(context?: common.Context): Promise<PairedComputerItem[]> {
  if (context === undefined) {
    return [];
  }
  let records: PairedComputerRecord[];
  try {
    records = await loadPairedComputerRecords(context);
  } catch (_) {
    return [];
  }
  if (records.length > 0) {
    syncCachedPairedSets(records);
  } else {
    let summaryLoaded = false;
    try {
      const summary = await loadPairingSummary();
      summaryLoaded = summary !== undefined;
    } catch (_) {
      summaryLoaded = false;
    }
    if (!summaryLoaded) {
      syncCachedPairedSets(records);
    }
  }
  const items: PairedComputerItem[] = [];
  for (let index = 0; index < records.length; index++) {
    items.push(recordToPairedItem(records[index]));
  }
  return items;
}

export async function resolvePrimaryTargetComputer(context?: common.Context): Promise<TargetComputerSummary> {
  const items = await loadPairedComputers(context);
  if (items.length > 0) {
    let chosen: PairedComputerItem = items[0];
    for (let i = 0; i < items.length; i++) {
      if (items[i].isDefault) {
        chosen = items[i];
        break;
      }
    }
    return {
      hasPairing: true,
      deviceId: chosen.deviceId,
      deviceName: chosen.deviceName.length > 0 ? chosen.deviceName : 'Windows 电脑',
      endpoint: chosen.endpoint,
      isOnline: chosen.isOnline,
      isDefault: chosen.isDefault,
      needsRepairing: chosen.needsRepairing
    };
  }
  try {
    const summary = await loadPairingSummary();
    if (summary !== undefined) {
      return {
        hasPairing: true,
        deviceId: summary.deviceId,
        deviceName: 'Windows 电脑',
        endpoint: summary.address + ':' + summary.port,
        isOnline: controlChannelManager().isComputerOnline(summary.deviceId),
        isDefault: true,
        needsRepairing: false
      };
    }
  } catch (_) {
  }
  return {
    hasPairing: false,
    deviceId: '',
    deviceName: '',
    endpoint: '',
    isOnline: false,
    isDefault: false,
    needsRepairing: false
  };
}

export async function loadThemePreference(context: common.Context): Promise<AppThemeMode> {
  return await loadAppThemeMode(context);
}

export async function saveThemePreference(context: common.Context, mode: AppThemeMode): Promise<void> {
  await saveAppThemeMode(context, mode);
}

export async function scanNearbyComputers(context: common.Context): Promise<ScanComputersResult> {
  let records: PairedComputerRecord[] = [];
  try {
    records = await loadPairedComputerRecords(context);
  } catch (_) {
    records = [];
  }
  const knownIps: string[] = [];
  const pairedServerIds: string[] = [];
  const pairedEndpointsWithoutServerId: Set<string> = new Set<string>();
  const knownRecordDeviceIds: Set<string> = new Set<string>();
  if (records.length > 0) {
    syncCachedPairedSets(records);
  }
  cachedPairedServerIds.forEach((serverId: string) => {
    if (pairedServerIds.indexOf(serverId) < 0) {
      pairedServerIds.push(serverId);
    }
  });
  cachedPairedEndpoints.forEach((endpoint: string) => {
    pairedEndpointsWithoutServerId.add(endpoint);
  });
  for (let index = 0; index < records.length; index++) {
    const record = records[index];
    knownRecordDeviceIds.add(record.deviceId);
    if (record.address.length > 0 && knownIps.indexOf(record.address) < 0) {
      knownIps.push(record.address);
    }
    if (record.needsRepairing === true) {
      continue;
    }
    if (record.serverId.length > 0) {
      if (pairedServerIds.indexOf(record.serverId) < 0) {
        pairedServerIds.push(record.serverId);
      }
    } else {
      pairedEndpointsWithoutServerId.add(record.address + ':' + String(record.port));
    }
  }
  try {
    const summary = await loadPairingSummary();
    // 仅当 records 中尚无该设备记录（例如旧版纯 Asset 配对或列表写入缺失）时才退化使用 summary 端点去重，
    // 避免已标记 needsRepairing 的失配默认电脑被错误隐藏，妨碍用户在附近列表中重新配对。
    if (summary !== undefined && !knownRecordDeviceIds.has(summary.deviceId)) {
      pairedEndpointsWithoutServerId.add(summary.address + ':' + String(summary.port));
    }
  } catch (_) {
  }

  let clientId = '';
  try {
    clientId = await loadOrCreateClientInstanceId(context);
  } catch (_) {
    clientId = '';
  }

  discoveredHosts.clear();
  let discovered: DiscoveredComputerInfo[];
  try {
    discovered = await discoverNearbyComputers(knownIps, pairedServerIds, clientId);
  } catch (_) {
    return { computers: [], statusText: '扫描附近电脑时出现异常，请确认已授予局域网权限后重试。', isError: true };
  }
  const computers: NearbyComputerItem[] = [];
  for (let index = 0; index < discovered.length; index++) {
    const info = discovered[index];
    discoveredHosts.set(info.instanceId, discoveredToHostInfo(info));
    // 已记录 serverId 的旧电脑绝不进入 pairedEndpointsWithoutServerId，确保 DHCP 复用旧 IP 时不误隐藏全新电脑；
    // 刚扫码完成尚未收到 hello 的空 serverId 记录仍在 pairedEndpointsWithoutServerId 中，确保不会在附近列表中重复展示。
    const alreadyPaired = info.isPaired ||
      (info.serverId.length > 0 && pairedServerIds.indexOf(info.serverId) >= 0) ||
      pairedEndpointsWithoutServerId.has(info.address + ':' + String(info.httpsPort));
    if (!alreadyPaired) {
      computers.push(discoveredToNearbyItem(info));
    }
  }
  let statusText = '';
  if (computers.length === 0) {
    statusText = discovered.length > 0
      ? '附近未发现新的未配对电脑（已连接过的电脑已在下方列表显示）。'
      : '附近暂未发现可连接的电脑。请确认电脑端已启动鸿窗互联并处于同一局域网，或使用「扫码配对」。';
  }
  return {
    computers: computers,
    statusText: statusText,
    isError: false
  };
}

function copyOutgoingState(state: OutgoingPairRequestState): OutgoingPairRequestState {
  return {
    active: state.active,
    targetName: state.targetName,
    targetEndpoint: state.targetEndpoint,
    verificationCode: state.verificationCode,
    statusText: state.statusText,
    isError: state.isError,
    requestId: state.requestId,
    targetInstanceId: state.targetInstanceId,
    pollToken: state.pollToken,
    userConfirmedCode: state.userConfirmedCode,
    peerApproved: state.peerApproved,
    approvedDeviceId: state.approvedDeviceId,
    approvedCredential: state.approvedCredential
  };
}

async function finalizeOutgoingPair(context: common.Context, state: OutgoingPairRequestState,
  hostInfo: DiscoverHostInfo): Promise<OutgoingPairRequestState> {
  const next = copyOutgoingState(state);
  try {
    await finalizeConfirmedPairRequest(context, hostInfo, state.requestId, state.pollToken,
      state.approvedDeviceId, state.approvedCredential);
    await controlChannelManager().applyAutoConnectPolicy(context);
  } catch (error) {
    const message = error instanceof Error && error.message.length > 0 ?
      error.message : '双端核验码已确认一致，但保存配对失败，请重新扫描后再试。';
    if (message.indexOf('请检查网络连接后重试') >= 0) {
      next.active = true;
      next.isError = false;
      next.userConfirmedCode = false;
      next.statusText = message;
      return next;
    }
    next.active = false;
    next.isError = true;
    next.statusText = message;
    return next;
  }
  next.active = false;
  next.isError = false;
  next.userConfirmedCode = true;
  next.peerApproved = true;
  next.approvedCredential = '';
  next.statusText = '双端核验码已确认一致，已建立安全控制连接。';
  return next;
}

export async function requestConnection(context: common.Context,
  target: NearbyComputerItem): Promise<OutgoingPairRequestState> {
  const endpoint = target.address + ':' + String(target.port);
  let hostInfo: DiscoverHostInfo;
  try {
    hostInfo = await resolveHostInfo(target);
  } catch (_) {
    return {
      active: false,
      targetName: target.deviceName,
      targetEndpoint: endpoint,
      verificationCode: '',
      statusText: '无法读取该电脑的连接信息，请重新扫描后再试。',
      isError: true,
      requestId: '',
      targetInstanceId: target.instanceId,
      pollToken: '',
      userConfirmedCode: false,
      peerApproved: false,
      approvedDeviceId: '',
      approvedCredential: ''
    };
  }
  let clientId = '';
  try {
    clientId = await loadOrCreateClientInstanceId(context);
  } catch (_) {
    clientId = '';
  }
  try {
    const ticket = await submitPairRequest(hostInfo, localPhoneDisplayName(), clientId);
    return {
      active: true,
      targetName: hostInfo.deviceName.length > 0 ? hostInfo.deviceName : target.deviceName,
      targetEndpoint: endpoint,
      verificationCode: ticket.verificationCode,
      statusText: '请核对双端显示的 6 位核验码是否完全一致：一致请点击下方「号码一致，确认连接」，同时在电脑端点击「允许连接」。',
      isError: false,
      requestId: ticket.requestId,
      targetInstanceId: target.instanceId,
      pollToken: ticket.pollToken,
      userConfirmedCode: false,
      peerApproved: false,
      approvedDeviceId: '',
      approvedCredential: ''
    };
  } catch (_) {
    return {
      active: false,
      targetName: target.deviceName,
      targetEndpoint: endpoint,
      verificationCode: '',
      statusText: '发起连接请求失败，请确认电脑端允许附近手机直接配对后重试。',
      isError: true,
      requestId: '',
      targetInstanceId: target.instanceId,
      pollToken: '',
      userConfirmedCode: false,
      peerApproved: false,
      approvedDeviceId: '',
      approvedCredential: ''
    };
  }
}

export async function pollOutgoingRequest(context: common.Context,
  state: OutgoingPairRequestState): Promise<OutgoingPairRequestState> {
  if (!state.active || state.requestId.length === 0) {
    return state;
  }
  const hostInfo = discoveredHosts.get(state.targetInstanceId);
  if (hostInfo === undefined) {
    const lost = copyOutgoingState(state);
    lost.active = false;
    lost.statusText = '连接信息已失效，请重新扫描后再试。';
    lost.isError = true;
    return lost;
  }
  let status = '';
  let resultDeviceId = '';
  let resultCredential = '';
  try {
    const result = await pollPairRequestOnce(context, hostInfo, state.requestId, state.pollToken);
    status = result.status;
    resultDeviceId = result.deviceId;
    resultCredential = result.credential;
  } catch (_) {
    const retry = copyOutgoingState(state);
    retry.active = true;
    retry.statusText = '暂时无法获取电脑端确认状态，正在继续重试…';
    retry.isError = false;
    return retry;
  }

  if (status === 'approved') {
    const approved = copyOutgoingState(state);
    approved.peerApproved = true;
    approved.approvedDeviceId = resultDeviceId;
    approved.approvedCredential = resultCredential;
    approved.active = true;
    approved.isError = false;
    approved.statusText = state.userConfirmedCode
      ? '双端均已确认，正在建立安全控制连接…'
      : '电脑端已允许连接！请核对上方 6 位核验码与电脑显示一致后，点击「号码一致，确认连接」完成配对。';
    return approved;
  }
  if (status === 'pending') {
    const pending = copyOutgoingState(state);
    pending.active = true;
    pending.statusText = '已提交连接请求，正在等待电脑端核对核验码…';
    pending.isError = false;
    return pending;
  }

  if (status === 'redeemed' && state.peerApproved && state.approvedDeviceId.length > 0) {
    const waiting = copyOutgoingState(state);
    waiting.active = true;
    waiting.isError = false;
    waiting.statusText = '电脑端已允许连接！请核对上方 6 位核验码与电脑显示一致后，点击「号码一致，确认连接」完成配对。';
    return waiting;
  }

  discardPendingPairKey(state.requestId);
  let message = '电脑端处理了该连接请求，请刷新已配对设备。';
  if (status === 'rejected') {
    message = '电脑端已拒绝或取消本次连接请求。';
  } else if (status === 'cancelled') {
    message = '本次配对请求已取消。';
  } else if (status === 'expired') {
    message = '连接请求已超时，请重新发起。';
  } else if (status === 'redeemed') {
    message = '该连接请求已完成兑换，请刷新已配对设备。';
  }
  const finished = copyOutgoingState(state);
  finished.active = false;
  finished.statusText = message;
  finished.isError = true;
  return finished;
}

export async function confirmOutgoingPairCode(context: common.Context,
  state: OutgoingPairRequestState): Promise<OutgoingPairRequestState> {
  const confirmed = copyOutgoingState(state);
  confirmed.userConfirmedCode = true;
  if (!state.peerApproved) {
    confirmed.statusText = '已确认手机端核验码一致，正在等待电脑端点击「允许连接」…';
    return confirmed;
  }
  const hostInfo = discoveredHosts.get(state.targetInstanceId);
  if (hostInfo === undefined) {
    confirmed.active = false;
    confirmed.isError = true;
    confirmed.statusText = '连接信息已失效，请重新扫描后再试。';
    return confirmed;
  }
  return finalizeOutgoingPair(context, confirmed, hostInfo);
}

export function cancelOutgoingRequest(state: OutgoingPairRequestState): OutgoingPairRequestState {
  const next = copyOutgoingState(state);
  if (state.requestId.length > 0) {
    const hostInfo = discoveredHosts.get(state.targetInstanceId);
    cancelPairRequest(hostInfo, state.requestId, state.pollToken).catch(() => {});
  }
  next.active = false;
  next.verificationCode = '';
  next.statusText = '已取消本次配对请求。';
  next.isError = false;
  return next;
}

export async function setDefaultComputer(context: common.Context,
  deviceId: string): Promise<DiscoveryActionResult> {
  if (deviceId.length === 0) {
    return { success: false, statusText: '未找到要设为默认连接设备的电脑。', isError: true };
  }
  let applied = false;
  try {
    applied = await setDefaultPairedComputer(context, deviceId);
  } catch (_) {
    return { success: false, statusText: '保存默认连接设备失败，请稍后重试。', isError: true };
  }
  if (!applied) {
    return { success: false, statusText: '未找到该电脑的配对记录，无法设为默认连接设备。', isError: true };
  }
  await controlChannelManager().applyAutoConnectPolicy(context);
  return { success: true, statusText: '已将这台电脑设为默认连接设备。', isError: false };
}

export async function removePairedComputer(context: common.Context,
  deviceId: string): Promise<DiscoveryActionResult> {
  if (deviceId.length === 0) {
    return { success: false, statusText: '未找到要删除的配对电脑。', isError: true };
  }
  try {
    controlChannelManager().disconnectComputer(deviceId, false);
    const pairing = await loadStoredPairingByDevice(deviceId);
    if (pairing !== undefined) {
      await pairedTransferRequest(pairing, http.RequestMethod.DELETE,
        '/v1/devices/' + encodeURIComponent(deviceId), undefined, 2500, 0).catch(() => {});
    }
    await removeStoredPairingByDevice(deviceId).catch(() => {});
    await removePairedComputerRecord(context, deviceId);
    await resetDeviceEventSync(context, deviceId).catch(() => {});
    const remaining = await loadPairedComputerRecords(context).catch((): PairedComputerRecord[] => []);
    syncCachedPairedSets(remaining);
    syncWidgetCardsFromBridge(context);
  } catch (_) {
    return { success: false, statusText: '删除配对时出现异常，请稍后重试。', isError: true };
  }
  await controlChannelManager().applyAutoConnectPolicy(context);
  return { success: true, statusText: '已删除配对并撤销授权。', isError: false };
}

export async function connectComputer(context: common.Context, deviceId: string): Promise<DiscoveryActionResult> {
  if (deviceId.length === 0) {
    return { success: false, statusText: '未找到要连接的电脑。', isError: true, wasRevoked: false };
  }
  const outcome = await controlChannelManager().connectComputerDetailed(context, deviceId, false)
    .catch((): ConnectOutcome => 'unreachable');
  if (outcome === 'revoked') {
    return {
      success: false,
      statusText: '该电脑端凭证已失效，已标记为「需重新配对」，请在上方重新请求连接、扫码配对或手动删除。',
      isError: true,
      wasRevoked: true
    };
  }
  if (outcome === 'unreachable') {
    return {
      success: false,
      statusText: '无法连接该电脑，请确认电脑端已启动鸿窗互联并处于同一局域网。',
      isError: true,
      wasRevoked: false
    };
  }
  return { success: true, statusText: '已建立与该电脑的安全控制连接。', isError: false, wasRevoked: false };
}

export async function updateComputerAddress(context: common.Context, deviceId: string,
  rawEndpoint: string, fallbackPort: string = '8443'): Promise<DiscoveryActionResult> {
  const trimmed = rawEndpoint.trim();
  let host = trimmed;
  let port = fallbackPort;
  const colonIndex = trimmed.indexOf(':');
  if (colonIndex >= 0) {
    host = trimmed.substring(0, colonIndex).trim();
    port = trimmed.substring(colonIndex + 1).trim();
  }
  if (host.length === 0 || port.length === 0) {
    return {
      success: false,
      statusText: '请输入有效的 IPv4 地址与端口（如 192.168.1.20:8443）。',
      isError: true
    };
  }
  const ok: boolean = await controlChannelManager().tryUpdateComputerEndpoint(context, deviceId, host, port, true)
    .catch((): boolean => false);
  if (!ok) {
    return {
      success: false,
      statusText: '新地址未能通过该电脑的证书与身份校验，请确认电脑端已启动且 IP:端口 正确。',
      isError: true
    };
  }
  return { success: true, statusText: '已验证电脑证书身份并更新连接地址。', isError: false };
}

export function disconnectComputer(deviceId: string): DiscoveryActionResult {
  if (deviceId.length === 0) {
    return { success: false, statusText: '未找到要断开的电脑。', isError: true };
  }
  controlChannelManager().disconnectComputer(deviceId);
  return { success: true, statusText: '已断开与该电脑的控制连接。', isError: false };
}

export async function syncAutoConnect(context: common.Context): Promise<void> {
  await controlChannelManager().applyAutoConnectPolicy(context);
}

function syncWidgetCardsFromBridge(context: common.Context | undefined): void {
  if (context === undefined) {
    return;
  }
  resolvePrimaryTargetComputer(context).then((target: TargetComputerSummary) => {
    syncWidgetCards(
      context,
      target.hasPairing,
      target.deviceName,
      target.isOnline,
      peekBackgroundKeepAliveEnabled(),
      target.needsRepairing
    ).catch(() => {
    });
  }).catch(() => {
  });
}

function applyMultiDeviceKeepAliveDecision(context: common.Context, shouldKeepAlive: boolean): void {
  setMultiDeviceKeepAlive(context, shouldKeepAlive).then(() => {
    if (!shouldKeepAlive && isAbilityInBackground()) {
      stopPhoneDiscoveryResponder();
    }
  }).catch(() => {
  });
}

function syncMultiDeviceKeepAliveState(context: common.Context | undefined): void {
  if (context === undefined) {
    return;
  }
  if (!peekBackgroundKeepAliveEnabled()) {
    applyMultiDeviceKeepAliveDecision(context, false);
    return;
  }
  loadPairedComputerRecords(context).then((records: PairedComputerRecord[]) => {
    const hasUsablePairing = records.some((record: PairedComputerRecord) => record.needsRepairing !== true);
    const shouldKeepAlive = peekBackgroundKeepAliveEnabled() &&
      (hasUsablePairing || controlChannelManager().hasAnyOnline());
    applyMultiDeviceKeepAliveDecision(context, shouldKeepAlive);
  }).catch(() => {
    applyMultiDeviceKeepAliveDecision(context,
      peekBackgroundKeepAliveEnabled() && controlChannelManager().hasAnyOnline());
  });
}

export function suspendControlForBackground(): void {
  clearFocusRetryTimer();
  awaitingOnlineForForegroundClipboard = false;
  dispatchClipboardPrompt({ visible: false, targetDeviceId: '', targetDeviceName: '', changeCount: 0 });
  dismissActionModalPrompt();
  controlChannelManager().notifyRemotePresenceForegroundChanged(false);
  if (shouldKeepBackgroundReachable()) {
    return;
  }
  controlChannelManager().suspendForBackground();
}

export async function resumeControlOnForeground(context: common.Context): Promise<void> {
  cachedAppContext = context;
  awaitingOnlineForForegroundClipboard = true;
  controlChannelManager().notifyRemotePresenceForegroundChanged(true);
  loadAutoCopyForegroundText(context).catch(() => {
  });
  await loadBackgroundKeepAliveEnabled(context).catch(() => false);
  ensureClipboardOnlineHookBound();
  await controlChannelManager().resumeOnForeground(context);
  syncMultiDeviceKeepAliveState(context);
  syncWidgetCardsFromBridge(context);
  scheduleForegroundClipboardCheck(context);
}

export async function loadBackgroundKeepAliveSetting(context: common.Context): Promise<boolean> {
  cachedAppContext = context;
  try {
    return await loadBackgroundKeepAliveEnabled(context);
  } catch (_) {
    return false;
  }
}

export async function saveBackgroundKeepAliveSetting(context: common.Context, enabled: boolean): Promise<void> {
  cachedAppContext = context;
  await saveBackgroundKeepAliveEnabled(context, enabled);
  syncMultiDeviceKeepAliveState(context);
  syncWidgetCardsFromBridge(context);
}

export async function loadHapticsSetting(context: common.Context): Promise<boolean> {
  cachedAppContext = context;
  try {
    return await loadHapticsEnabled(context);
  } catch (_) {
    return true;
  }
}

export async function saveHapticsSetting(context: common.Context, enabled: boolean): Promise<void> {
  cachedAppContext = context;
  await saveHapticsEnabled(context, enabled);
}

export function scheduleForegroundClipboardCheck(context: common.Context): void {
  cachedAppContext = context;
  ensureClipboardOnlineHookBound();
  awaitingOnlineForForegroundClipboard = true;
  checkForegroundClipboardRelay(context, true).catch(() => {
  });
  clearFocusRetryTimer();
  focusRetryTimer = setTimeout(() => {
    focusRetryTimer = -1;
    if (!isAbilityInBackground() && awaitingOnlineForForegroundClipboard) {
      checkForegroundClipboardRelay(context, false).catch(() => {
      });
    }
  }, 320);
}

export async function loadForegroundAutoCopySetting(context: common.Context): Promise<boolean> {
  cachedAppContext = context;
  try {
    return await loadAutoCopyForegroundText(context);
  } catch (_) {
    return false;
  }
}

export async function saveForegroundAutoCopySetting(context: common.Context, enabled: boolean): Promise<void> {
  cachedAppContext = context;
  await saveAutoCopyForegroundText(context, enabled);
}

export async function loadForegroundAutoSendClipboardSetting(context: common.Context): Promise<boolean> {
  cachedAppContext = context;
  try {
    return await loadAutoSendClipboardOnForeground(context);
  } catch (_) {
    return false;
  }
}

export async function saveForegroundAutoSendClipboardSetting(context: common.Context, enabled: boolean): Promise<void> {
  cachedAppContext = context;
  if (enabled) {
    let baselineCount: number = -1;
    try {
      baselineCount = pasteboard.getSystemPasteboard().getChangeCount();
    } catch (error) {
      hilog.warn(0x0227, 'HclClipboard', 'getChangeCount failed when enabling: %{public}s', String(error));
      baselineCount = -1;
    }
    await saveAutoSendClipboardOnForeground(context, true, baselineCount);
  } else {
    awaitingOnlineForForegroundClipboard = false;
    dispatchClipboardPrompt({ visible: false, targetDeviceId: '', targetDeviceName: '', changeCount: 0 });
    await saveAutoSendClipboardOnForeground(context, false);
  }
}

export function markAppPasteboardWrite(context: common.Context | undefined, content: string): void {
  let changeCount: number = -1;
  try {
    changeCount = pasteboard.getSystemPasteboard().getChangeCount();
  } catch (_) {
    changeCount = -1;
  }
  recordSelfWrittenPasteboard(context !== undefined ? context : cachedAppContext, changeCount, content);
}

async function resolveOnlineTargetComputer(context: common.Context): Promise<PairedComputerRecord | undefined> {
  const records: PairedComputerRecord[] = await loadPairedComputerRecords(context);
  for (let i = 0; i < records.length; i++) {
    const record: PairedComputerRecord = records[i];
    if (record.needsRepairing === true) {
      continue;
    }
    if (!controlChannelManager().isComputerOnline(record.deviceId)) {
      continue;
    }
    if (record.isDefault || records.length === 1) {
      return record;
    }
  }
  return undefined;
}

export async function checkForegroundClipboardRelay(context: common.Context,
  fromForegroundEntry: boolean): Promise<void> {
  cachedAppContext = context;
  ensureClipboardOnlineHookBound();
  if (fromForegroundEntry) {
    awaitingOnlineForForegroundClipboard = true;
  }
  if (!awaitingOnlineForForegroundClipboard || isAbilityInBackground() || checkingForegroundClipboard) {
    return;
  }
  checkingForegroundClipboard = true;
  try {
    let autoSendEnabled: boolean = false;
    try {
      autoSendEnabled = await loadAutoSendClipboardOnForeground(context);
    } catch (_) {
      autoSendEnabled = false;
    }
    if (!autoSendEnabled) {
      awaitingOnlineForForegroundClipboard = false;
      dispatchClipboardPrompt({ visible: false, targetDeviceId: '', targetDeviceName: '', changeCount: 0 });
      return;
    }
    const target: PairedComputerRecord | undefined = await resolveOnlineTargetComputer(context);
    if (target === undefined) {
      return;
    }
    const sysBoard: pasteboard.SystemPasteboard = pasteboard.getSystemPasteboard();
    let currentCount: number = 0;
    try {
      currentCount = sysBoard.getChangeCount();
    } catch (_) {
      currentCount = 0;
    }
    const lastCount: number = await loadLastPasteboardChangeCount(context);
    hilog.info(0x0227, 'HclClipboard', 'check target=%{public}s current=%{public}d last=%{public}d',
      target.deviceName, currentCount, lastCount);
    if (currentCount <= 0) {
      return;
    }
    if (lastCount < 0) {
      await saveLastPasteboardChangeCount(context, currentCount);
      awaitingOnlineForForegroundClipboard = false;
      return;
    }
    if (currentCount === lastCount) {
      awaitingOnlineForForegroundClipboard = false;
      return;
    }
    // 安全与隐私加固：严禁在窗口重获焦时利用 PasteButton 临时授权静默直读或外发剪贴板，
    // 统一弹出底部 5 秒确认弹窗，仅在用户主动点击 PasteButton 的 onClick 内读取并过滤敏感内容。
    hilog.info(0x0227, 'HclClipboard', 'clipboard changed, prompt confirmation count=%{public}d', currentCount);
    awaitingOnlineForForegroundClipboard = false;
    dispatchClipboardPrompt({
      visible: true,
      targetDeviceId: target.deviceId,
      targetDeviceName: target.deviceName.length > 0 ? target.deviceName : 'Windows 电脑',
      changeCount: currentCount,
      isDefaultTarget: target.isDefault
    });
  } finally {
    checkingForegroundClipboard = false;
  }
}

export async function confirmForegroundClipboardQuickSend(context: common.Context, targetDeviceId: string,
  targetDeviceName: string, changeCount: number): Promise<void> {
  if (clipboardQuickSendInFlight) {
    dispatchClipboardToast('正在读取剪贴板，请稍候…');
    return;
  }
  clipboardQuickSendInFlight = true;
  cachedAppContext = context;
  try {
    const sysBoard: pasteboard.SystemPasteboard = pasteboard.getSystemPasteboard();
    let latestCount: number = changeCount;
    try {
      latestCount = sysBoard.getChangeCount();
    } catch (_) {
      latestCount = changeCount;
    }
    let directText: string = '';
    try {
      // 在 PasteButton 尚未卸载前先完成授权读取，避免 IPC 途中销毁安全组件导致临时授权失效。
      const pasteData: pasteboard.PasteData = await sysBoard.getData();
      directText = extractSafeClipboardText(pasteData);
    } catch (_) {
      dispatchClipboardPrompt({ visible: false, targetDeviceId: '', targetDeviceName: '', changeCount: 0 });
      dispatchClipboardToast('未能读取剪贴板内容，请重试。');
      return;
    }
    dispatchClipboardPrompt({ visible: false, targetDeviceId: '', targetDeviceName: '', changeCount: 0 });
    if (directText.trim().length === 0) {
      await saveLastPasteboardChangeCount(context, latestCount);
      dispatchClipboardToast('当前剪贴板无可用文本或网络链接，已跳过发送。');
      return;
    }
    await saveLastPasteboardChangeCount(context, latestCount);
    if (directText === peekLastSelfWrittenPasteboardText(latestCount)) {
      return;
    }
    if (isLikelySensitiveClipboardText(directText)) {
      dispatchClipboardToast('检测到疑似验证码/密码/凭据，已取消自动发送；如需发送请在“消息”页手动确认。');
      return;
    }
    if (utf8ByteLength(directText) > maxMessageUtf8Bytes) {
      dispatchClipboardToast('剪贴板文本超过 64 KiB 上限，请改用文件分享。');
      return;
    }
    const kind = classifyTextOrLink(directText);
    const pairing = await loadStoredPairingByDevice(targetDeviceId);
    if (pairing === undefined) {
      dispatchClipboardToast('未找到目标电脑配对信息，发送已取消。');
      return;
    }
    const outcome = await sendOrQueueMessage(context, pairing, directText, '手机剪贴板');
    hilog.info(0x0227, 'HclClipboard', 'quick sent len=%{public}d status=%{public}s', directText.length, outcome.status);
    if (outcome.status === 'sent') {
      dispatchClipboardToast('已将剪贴板' + (kind === 'link' ? '链接' : '文本') + '发送至 ' + targetDeviceName);
    } else {
      dispatchClipboardToast(outcome.statusMessage);
    }
    notifyControlEvents();
  } finally {
    clipboardQuickSendInFlight = false;
  }
}

export async function dismissForegroundClipboardPrompt(context: common.Context, changeCount: number): Promise<void> {
  cachedAppContext = context;
  dispatchClipboardPrompt({ visible: false, targetDeviceId: '', targetDeviceName: '', changeCount: 0 });
  await saveLastPasteboardChangeCount(context, changeCount);
}

async function handleInboundMessageArrival(msg: InboundComputerMessage, isRealtime: boolean): Promise<void> {
  const kindLabel: string = msg.kind === 'link' ? '链接' : '文本';
  const preview: string = msg.content.replace(/\s+/g, ' ').trim().substring(0, 36);
  let copied: boolean = false;
  if (isRealtime && !isAbilityInBackground() && msg.content.length > 0) {
    let autoCopy: boolean = peekAutoCopyForegroundText();
    if (!isAutoCopyForegroundTextLoaded() && cachedAppContext !== undefined) {
      try {
        autoCopy = await loadAutoCopyForegroundText(cachedAppContext);
      } catch (_) {
        autoCopy = false;
      }
    }
    if (autoCopy && !isAbilityInBackground()) {
      try {
        const pasteData = pasteboard.createData(pasteboard.MIMETYPE_TEXT_PLAIN, msg.content);
        const prop: pasteboard.PasteDataProperty = pasteData.getProperty();
        prop.shareOption = pasteboard.ShareOption.LOCALDEVICE;
        pasteData.setProperty(prop);
        await pasteboard.getSystemPasteboard().setData(pasteData);
        copied = true;
        markAppPasteboardWrite(cachedAppContext, msg.content);
      } catch (_) {
        copied = false;
      }
    }
  }
  if (copied) {
    dispatchConnectionNotice('online_manual', '电脑发来' + kindLabel + '（已复制到剪贴板）：' + preview);
  } else if (isRealtime && !isAbilityInBackground()) {
    const peerLabel: string = msg.deviceName.length > 0 ? msg.deviceName : '已配对电脑';
    dispatchActionModalPrompt({
      visible: true,
      title: '收到来自 ' + peerLabel + ' 的' + kindLabel,
      detail: preview.length > 0 ? preview : '点击「查看消息」打开文本与剪贴板记录。',
      confirmLabel: '查看消息',
      targetRoute: 'SendConfirm'
    });
  } else if (isRealtime && isAbilityInBackground()) {
    const peerLabel: string = msg.deviceName.length > 0 ? msg.deviceName : '已配对电脑';
    if (cachedAppContext !== undefined) {
      publishIncomingArrivalBanner(
        cachedAppContext,
        'message',
        peerLabel + ' 发来' + kindLabel,
        preview.length > 0 ? preview : '点按查看收到的' + kindLabel,
        'SendConfirm'
      ).catch(() => {
      });
    }
    dispatchConnectionNotice('online_manual', '电脑发来' + kindLabel + '：' + preview);
  } else {
    dispatchConnectionNotice('online_manual', '电脑发来' + kindLabel + '：' + preview);
  }
}

export function subscribeControlEvents(onStateChanged: () => void): void {
  ensureWakeHandlerBound();
  ensureClipboardOnlineHookBound();
  if (controlEventListeners.indexOf(onStateChanged) < 0) {
    controlEventListeners.push(onStateChanged);
  }
  if (controlEventsBound) {
    return;
  }
  controlEventsBound = true;
  subscribeInboundMessages((msg: InboundComputerMessage, isRealtime: boolean) => {
    notifyControlEvents();
    handleInboundMessageArrival(msg, isRealtime).catch(() => {
    });
  });
  registerHapticSystemDisabledHandler(() => {
    dispatchClipboardToast('未触发震动：请前往系统「设置 → 声音和振动」开启「系统触感反馈」');
  });
  registerContinuousTaskCancelHandler(() => {
    if (isAbilityInBackground() && !controlChannelManager().hasActiveTransfer()) {
      stopPhoneDiscoveryResponder();
      controlChannelManager().suspendForBackground();
      syncWidgetCardsFromBridge(cachedAppContext);
    }
  });
  const manager = controlChannelManager();
  manager.onOnlineChanged((_deviceId: string, _online: boolean) => {
    syncMultiDeviceKeepAliveState(cachedAppContext);
    syncWidgetCardsFromBridge(cachedAppContext);
    notifyControlEvents();
  });
  manager.onOfferChanged((notice: ControlOfferNotice) => {
    if (notice.active && notice.fileName.length > 0) {
      const hasQueue = notice.queueTotal !== undefined && notice.queueTotal > 1 &&
        notice.queueIndex !== undefined && notice.queueIndex > 0;
      const modalTitle = hasQueue
        ? `电脑端发送文件（${notice.queueIndex}/${notice.queueTotal}）：「${notice.fileName}」`
        : '电脑端分享了文件：「' + notice.fileName + '」';
      if (!isAbilityInBackground()) {
        dispatchActionModalPrompt({
          visible: true,
          title: modalTitle,
          detail: hasQueue
            ? `共 ${notice.queueTotal} 个文件，是否立即前往文件接收页面连续接收？`
            : '是否立即前往文件接收页面查看并下载？',
          confirmLabel: '前往接收',
          targetRoute: 'ReceiveShare'
        });
      } else {
        if (cachedAppContext !== undefined) {
          publishIncomingArrivalBanner(
            cachedAppContext,
            'file',
            hasQueue ? `鸿窗互联 · 文件 ${notice.queueIndex}/${notice.queueTotal}` : '鸿窗互联 · 收到电脑文件',
            `${notice.fileName}（点按前往接收）`,
            'ReceiveShare'
          ).catch(() => {
          });
        }
        dispatchConnectionNotice('online_manual',
          hasQueue
            ? `电脑端正在发送第 ${notice.queueIndex}/${notice.queueTotal} 个文件「${notice.fileName}」`
            : '电脑端已分享文件「' + notice.fileName + '」，请前往「传输」接收');
      }
    }
    notifyControlEvents();
  });
  manager.onPreferencesPushed((_autoScan: boolean, _mode: AutoConnectMode) => {
    notifyControlEvents();
  });
  manager.onRevoked((_deviceId: string) => {
    cachedPairedServerIds.clear();
    cachedPairedEndpoints.clear();
    syncMultiDeviceKeepAliveState(cachedAppContext);
    syncWidgetCardsFromBridge(cachedAppContext);
    if (isAbilityInBackground() && cachedAppContext !== undefined) {
      publishIncomingArrivalBanner(
        cachedAppContext,
        'revoked',
        '鸿窗互联 · 授权已失效',
        '电脑已删除配对或撤销授权，点按重新配对。',
        'Home'
      ).catch(() => {
      });
    }
    notifyControlEvents();
  });
}

export function unsubscribeControlEvents(onStateChanged: () => void): void {
  const index = controlEventListeners.indexOf(onStateChanged);
  if (index >= 0) {
    controlEventListeners.splice(index, 1);
  }
}

function notifyControlEvents(): void {
  for (let index = 0; index < controlEventListeners.length; index++) {
    controlEventListeners[index]();
  }
}

export function subscribeConnectionNotices(cb: ConnectionNoticeCallback): void {
  if (connectionNoticeListeners.indexOf(cb) < 0) {
    connectionNoticeListeners.push(cb);
  }
  const manager = controlChannelManager();
  if (!connectionTransitionsBound) {
    connectionTransitionsBound = true;
    manager.onOnlineTransition(onlineTransitionListener);
  }
  if (!connectionRevokedBound) {
    connectionRevokedBound = true;
    manager.onRevoked(revokedNoticeListener);
  }
}

export function unsubscribeConnectionNotices(cb: ConnectionNoticeCallback): void {
  const index = connectionNoticeListeners.indexOf(cb);
  if (index >= 0) {
    connectionNoticeListeners.splice(index, 1);
  }
  if (connectionNoticeListeners.length === 0) {
    const manager = controlChannelManager();
    if (connectionTransitionsBound) {
      connectionTransitionsBound = false;
      manager.offOnlineTransition(onlineTransitionListener);
    }
  }
}

export function getComputerClockSync(deviceId: string): ClockSyncSnapshot | undefined {
  return controlChannelManager().getClockSyncSnapshot(deviceId);
}
