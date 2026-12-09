/**
 * 发现与控制 UI 门面。
 * 职责：为 ArkUI 视图统筹 DeviceSettingsStore、LanDiscoveryManager、PairRequestClient 与 ControlChannelManager。
 * 并发：缓存已配对服务端 ID 与端点集合，订阅控制事件后统一通知视图刷新。
 * 生命周期：连接/吊销/分享事件经监听器分发横幅提示，视图订阅与退订成对管理。
 * 安全边界：仅暴露经过校验的操作结果，端点变更与删除均走底层认证流程。
 */
import { common } from '@kit.AbilityKit';
import { http } from '@kit.NetworkKit';
import {
  loadAutoConnectMode,
  loadAutoScanEnabled,
  loadOrCreateClientInstanceId,
  loadPairedComputerRecords,
  PairedComputerRecord,
  removePairedComputerRecord,
  saveAutoConnectMode,
  saveAutoScanEnabled,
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
  DiscoverHostInfo,
  fetchDiscoverInfo,
  finalizeConfirmedPairRequest,
  localPhoneDisplayName,
  pollPairRequestOnce,
  submitPairRequest
} from '../discovery/PairRequestClient';
import { ConnectOutcome, ControlOfferNotice, controlChannelManager } from '../discovery/ControlChannelManager';
import { loadPairingSummary, loadStoredPairingByDevice, removeStoredPairingByDevice } from '../pairing/PairingAsset';
import { pairedTransferRequest } from '../pairing/PairingConnection';

export type AutoConnectMode = 'never' | 'defaultOnly' | 'allPaired';

export interface NearbyComputerItem {
  instanceId: string;
  deviceName: string;
  address: string;
  port: number;
  isPaired: boolean;
}

export interface PairedComputerItem {
  deviceId: string;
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

type ControlEventCallback = () => void;

const discoveredHosts: Map<string, DiscoverHostInfo> = new Map<string, DiscoverHostInfo>();
const cachedPairedServerIds: Set<string> = new Set<string>();
const cachedPairedEndpoints: Set<string> = new Set<string>();
const controlEventListeners: ControlEventCallback[] = [];
let controlEventsBound: boolean = false;

const connectionNoticeListeners: ConnectionNoticeCallback[] = [];
let connectionTransitionsBound: boolean = false;
let connectionRevokedBound: boolean = false;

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

const revokedNoticeListener = (deviceId: string): void => {
  dispatchConnectionNotice('revoked', '电脑端凭证已失效，记录已标记为「需重新配对」（可在列表中重新配对或手动删除）。');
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
    }
    cachedPairedEndpoints.add(record.address + ':' + String(record.port));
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
  ensureWakeHandlerBound();
  let autoScanEnabled = true;
  try {
    autoScanEnabled = await loadAutoScanEnabled(context);
  } catch (_) {
    autoScanEnabled = true;
  }
  const knownIps: string[] = [];
  try {
    const records = await loadPairedComputerRecords(context);
    for (let index = 0; index < records.length; index++) {
      const address = records[index].address;
      if (address.length > 0 && knownIps.indexOf(address) < 0) {
        knownIps.push(address);
      }
    }
  } catch (_) {
    knownIps.length = 0;
  }
  const clientId = await loadOrCreateClientInstanceId(context);
  await syncPhoneDiscoveryResponder(autoScanEnabled, knownIps, clientId);
}

export function stopDiscoveryResponder(): void {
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

export async function scanNearbyComputers(context: common.Context): Promise<ScanComputersResult> {
  let records: PairedComputerRecord[] = [];
  try {
    records = await loadPairedComputerRecords(context);
  } catch (_) {
    records = [];
  }
  const knownIps: string[] = [];
  const pairedServerIds: string[] = [];
  const pairedEndpoints: Set<string> = new Set<string>();
  try {
    const summary = await loadPairingSummary();
    if (summary !== undefined) {
      pairedEndpoints.add(summary.address + ':' + String(summary.port));
    }
  } catch (_) {
  }
  if (records.length > 0) {
    syncCachedPairedSets(records);
  }
  cachedPairedServerIds.forEach((serverId: string) => {
    if (pairedServerIds.indexOf(serverId) < 0) {
      pairedServerIds.push(serverId);
    }
  });
  cachedPairedEndpoints.forEach((endpoint: string) => {
    pairedEndpoints.add(endpoint);
  });
  for (let index = 0; index < records.length; index++) {
    const record = records[index];
    if (record.address.length > 0 && knownIps.indexOf(record.address) < 0) {
      knownIps.push(record.address);
    }
    if (record.needsRepairing === true) {
      continue;
    }
    if (record.serverId.length > 0 && pairedServerIds.indexOf(record.serverId) < 0) {
      pairedServerIds.push(record.serverId);
    }
    pairedEndpoints.add(record.address + ':' + String(record.port));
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
    const alreadyPaired = info.isPaired ||
      (info.serverId.length > 0 && pairedServerIds.indexOf(info.serverId) >= 0) ||
      pairedEndpoints.has(info.address + ':' + String(info.httpsPort));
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
  } catch (_) {
    next.active = false;
    next.isError = true;
    next.statusText = '双端核验码已确认一致，但保存配对失败，请重新扫描后再试。';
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
      statusText: '发起连接请求失败，请确认电脑端仍在等待连接后重试。',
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

  if (status === 'approved' && resultDeviceId.length > 0) {
    const approved = copyOutgoingState(state);
    approved.peerApproved = true;
    approved.approvedDeviceId = resultDeviceId;
    approved.approvedCredential = resultCredential;
    if (state.userConfirmedCode) {
      return finalizeOutgoingPair(context, approved, hostInfo);
    }
    approved.active = true;
    approved.isError = false;
    approved.statusText = '电脑端已允许连接！请核对上方 6 位核验码与电脑显示一致后，点击「号码一致，确认连接」完成配对。';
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

  let message = '电脑端处理了该连接请求，请刷新已配对设备。';
  if (status === 'rejected') {
    message = '电脑端已拒绝本次连接请求。';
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
  if (!state.peerApproved || state.approvedDeviceId.length === 0) {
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
  next.active = false;
  next.verificationCode = '';
  next.statusText = '已取消等待电脑端确认。';
  next.isError = false;
  return next;
}

export async function setDefaultComputer(context: common.Context,
  deviceId: string): Promise<DiscoveryActionResult> {
  if (deviceId.length === 0) {
    return { success: false, statusText: '未找到要设为默认的电脑。', isError: true };
  }
  let applied = false;
  try {
    applied = await setDefaultPairedComputer(context, deviceId);
  } catch (_) {
    return { success: false, statusText: '保存默认电脑失败，请稍后重试。', isError: true };
  }
  if (!applied) {
    return { success: false, statusText: '未找到该电脑的配对记录，无法设为默认。', isError: true };
  }
  await controlChannelManager().applyAutoConnectPolicy(context);
  return { success: true, statusText: '已将这台电脑设为默认电脑。', isError: false };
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
    const remaining = await loadPairedComputerRecords(context).catch((): PairedComputerRecord[] => []);
    syncCachedPairedSets(remaining);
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

export function suspendControlForBackground(): void {
  controlChannelManager().suspendForBackground();
}

export async function resumeControlOnForeground(context: common.Context): Promise<void> {
  await controlChannelManager().resumeOnForeground(context);
}

export function subscribeControlEvents(onStateChanged: () => void): void {
  ensureWakeHandlerBound();
  if (controlEventListeners.indexOf(onStateChanged) < 0) {
    controlEventListeners.push(onStateChanged);
  }
  if (controlEventsBound) {
    return;
  }
  controlEventsBound = true;
  const manager = controlChannelManager();
  manager.onOnlineChanged((_deviceId: string, _online: boolean) => {
    notifyControlEvents();
  });
  manager.onOfferChanged((notice: ControlOfferNotice) => {
    if (notice.active && notice.fileName.length > 0) {
      dispatchConnectionNotice('online_manual', '电脑端已分享文件「' + notice.fileName + '」，请前往「传输」接收');
    }
    notifyControlEvents();
  });
  manager.onPreferencesPushed((_autoScan: boolean, _mode: AutoConnectMode) => {
    notifyControlEvents();
  });
  manager.onRevoked((_deviceId: string) => {
    cachedPairedServerIds.clear();
    cachedPairedEndpoints.clear();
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
