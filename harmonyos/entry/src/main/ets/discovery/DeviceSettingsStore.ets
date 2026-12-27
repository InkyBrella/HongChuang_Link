/**
 * 设备设置持久化仓库。
 * 职责：保存已配对电脑元数据（地址/端口/证书/PIN/默认标记）与发现、自动连接偏好。
 * 并发：所有记录读改写经 runExclusive 串行队列，避免并发覆盖丢失。
 * 生命周期：写操作即时 flush；lastSeenMs 由控制通道心跳刷新。
 * 一致性：upsert/remove 保留 needsRepairing 语义，401/吊销后由上层置位为需重新配对。
 * 安全边界：仅在 /v1/devices/self 通过 CA+PIN 校验后才更新端点，不信任明文广播来源。
 */
import { common, ConfigurationConstant } from '@kit.AbilityKit';
import { preferences } from '@kit.ArkData';
import {
  activateDefaultPairingByDevice,
  loadStoredPairingByDevice,
  removeStoredPairingByDevice,
  savePairingForDevice,
  setPairingFilesDir
} from '../pairing/PairingAsset';
import { isWindowsEndpoint, PairingCredential, PairingPreview } from '../pairing/PairingCode';
import { invalidateSessionToken } from '../pairing/DeviceKeyAuth';

export type AutoConnectMode = 'never' | 'defaultOnly' | 'allPaired';

export type AppThemeMode = 'system' | 'light' | 'dark';

export interface PairedComputerRecord {
  deviceId: string;
  deviceName: string;
  address: string;
  port: string;
  serverId: string;
  caDer: string;
  pin: string;
  isDefault: boolean;
  lastSeenMs: number;
  needsRepairing?: boolean;
}

interface StoredRecordsEnvelope {
  records: PairedComputerRecord[];
}

const preferenceName = 'hongchuang-link-discovery';
const autoScanKey = 'auto-scan-enabled-v1';
const autoConnectKey = 'auto-connect-mode-v1';
const pairedComputersKey = 'paired-computers-json-v1';
const maxRecordsJsonLength = 60000;
const clientInstanceIdKey = 'local-client-instance-id-v1';
const autoCopyForegroundTextKey = 'auto-copy-foreground-text-v1';
const backgroundKeepAliveKey = 'background-keep-alive-enabled-v1';
const hapticsEnabledKey = 'haptics-enabled-v1';
const autoSendClipboardKey = 'auto-send-clipboard-on-foreground-v1';
const lastPasteboardChangeCountKey = 'last-pasteboard-change-count-v1';
const appThemeModeKey = 'app-theme-mode-v1';
let cachedAutoSendClipboard: boolean = false;
let cachedAutoSendClipboardLoaded: boolean = false;
let cachedLastPasteboardChangeCount: number = -1;
let cachedLastPasteboardCountLoaded: boolean = false;
let lastSelfWrittenPasteboardText: string = '';
let lastSelfWrittenPasteboardCount: number = -1;
let cachedClientInstanceId: string = '';
let cachedAutoCopyForegroundText: boolean = false;
let cachedAutoCopyLoaded: boolean = false;
let cachedBackgroundKeepAlive: boolean = false;
let cachedBackgroundKeepAliveLoaded: boolean = false;
let cachedHapticsEnabled: boolean = true;
let cachedHapticsLoaded: boolean = false;
let storeMutex: Promise<void> = Promise.resolve();

function runExclusive<T>(work: () => Promise<T>): Promise<T> {
  const result: Promise<T> = storeMutex.then((): Promise<T> => work(), (): Promise<T> => work());
  storeMutex = result.then((): void => {
  }, (): void => {
  });
  return result;
}

function normalizeMode(mode: string): AutoConnectMode {
  return mode === 'never' || mode === 'allPaired' ? mode : 'defaultOnly';
}

function validRecord(record: PairedComputerRecord | null): boolean {
  return record !== null && typeof record.deviceId === 'string' && record.deviceId.length > 0 &&
    typeof record.deviceName === 'string' && typeof record.address === 'string' && typeof record.port === 'string' &&
    typeof record.serverId === 'string' && typeof record.caDer === 'string' && typeof record.pin === 'string' &&
    typeof record.isDefault === 'boolean' && typeof record.lastSeenMs === 'number';
}

async function openStore(context: common.Context): Promise<preferences.Preferences> {
  return await preferences.getPreferences(context, { name: preferenceName });
}

async function writeRecords(context: common.Context, records: PairedComputerRecord[]): Promise<void> {
  setPairingFilesDir(context.filesDir);
  const store = await openStore(context);
  const envelope: StoredRecordsEnvelope = { records };
  await store.put(pairedComputersKey, JSON.stringify(envelope));
  await store.flush();
}

async function readRecordsRaw(context: common.Context): Promise<PairedComputerRecord[]> {
  setPairingFilesDir(context.filesDir);
  const store = await openStore(context);
  const raw = await store.get(pairedComputersKey, '');
  return typeof raw === 'string' ? parseRecords(raw) : [];
}

function parseRecords(raw: string): PairedComputerRecord[] {
  if (raw.length === 0 || raw.length > maxRecordsJsonLength) {
    return [];
  }
  let parsed: StoredRecordsEnvelope | null;
  try {
    parsed = JSON.parse(raw) as StoredRecordsEnvelope | null;
  } catch (_) {
    return [];
  }
  if (parsed === null || !Array.isArray(parsed.records)) {
    return [];
  }
  const records: PairedComputerRecord[] = [];
  for (let index = 0; index < parsed.records.length; index++) {
    const record = parsed.records[index];
    if (validRecord(record)) {
      const normalized: PairedComputerRecord = {
        deviceId: record.deviceId,
        deviceName: record.deviceName,
        address: record.address,
        port: record.port,
        serverId: record.serverId,
        caDer: record.caDer,
        pin: record.pin,
        isDefault: record.isDefault,
        lastSeenMs: record.lastSeenMs,
        needsRepairing: record.needsRepairing === true
      };
      records.push(normalized);
    }
  }
  return records;
}

export async function loadAutoScanEnabled(context: common.Context): Promise<boolean> {
  const store = await openStore(context);
  const value = await store.get(autoScanKey, true);
  if (typeof value === 'boolean') {
    return value;
  }
  return true;
}

export async function saveAutoScanEnabled(context: common.Context, enabled: boolean): Promise<void> {
  const store = await openStore(context);
  await store.put(autoScanKey, enabled);
  await store.flush();
}

export async function loadAutoConnectMode(context: common.Context): Promise<AutoConnectMode> {
  const store = await openStore(context);
  const value = await store.get(autoConnectKey, 'defaultOnly');
  if (typeof value === 'string') {
    return normalizeMode(value);
  }
  return 'defaultOnly';
}

export async function saveAutoConnectMode(context: common.Context, mode: AutoConnectMode): Promise<void> {
  const store = await openStore(context);
  await store.put(autoConnectKey, normalizeMode(mode));
  await store.flush();
}

export function normalizeAppThemeMode(mode: string): AppThemeMode {
  if (mode === 'light' || mode === 'dark') {
    return mode;
  }
  return 'system';
}

export function applyAppThemeMode(context: common.Context, mode: AppThemeMode): void {
  try {
    const appCtx = context.getApplicationContext();
    if (mode === 'dark') {
      appCtx.setColorMode(ConfigurationConstant.ColorMode.COLOR_MODE_DARK);
    } else if (mode === 'light') {
      appCtx.setColorMode(ConfigurationConstant.ColorMode.COLOR_MODE_LIGHT);
    } else {
      appCtx.setColorMode(ConfigurationConstant.ColorMode.COLOR_MODE_NOT_SET);
    }
  } catch (_) {
  }
}

export async function loadAppThemeMode(context: common.Context): Promise<AppThemeMode> {
  try {
    const store = await openStore(context);
    const value = await store.get(appThemeModeKey, 'system');
    if (typeof value === 'string') {
      return normalizeAppThemeMode(value);
    }
  } catch (_) {
  }
  return 'system';
}

export async function saveAppThemeMode(context: common.Context, mode: AppThemeMode): Promise<void> {
  const normalized = normalizeAppThemeMode(mode);
  const store = await openStore(context);
  await store.put(appThemeModeKey, normalized);
  await store.flush();
  applyAppThemeMode(context, normalized);
}

export async function loadAutoCopyForegroundText(context: common.Context): Promise<boolean> {
  const store = await openStore(context);
  const value = await store.get(autoCopyForegroundTextKey, false);
  const enabled: boolean = value === true;
  cachedAutoCopyForegroundText = enabled;
  cachedAutoCopyLoaded = true;
  return enabled;
}

export async function saveAutoCopyForegroundText(context: common.Context, enabled: boolean): Promise<void> {
  const store = await openStore(context);
  await store.put(autoCopyForegroundTextKey, enabled);
  await store.flush();
  cachedAutoCopyForegroundText = enabled;
  cachedAutoCopyLoaded = true;
}

export async function loadBackgroundKeepAliveEnabled(context: common.Context): Promise<boolean> {
  const store = await openStore(context);
  const value = await store.get(backgroundKeepAliveKey, false);
  const enabled: boolean = value === true;
  cachedBackgroundKeepAlive = enabled;
  cachedBackgroundKeepAliveLoaded = true;
  return enabled;
}

export async function saveBackgroundKeepAliveEnabled(context: common.Context, enabled: boolean): Promise<void> {
  const store = await openStore(context);
  await store.put(backgroundKeepAliveKey, enabled);
  await store.flush();
  cachedBackgroundKeepAlive = enabled;
  cachedBackgroundKeepAliveLoaded = true;
}

export function peekBackgroundKeepAliveEnabled(): boolean {
  return cachedBackgroundKeepAlive;
}

export function isBackgroundKeepAliveLoaded(): boolean {
  return cachedBackgroundKeepAliveLoaded;
}

export async function loadHapticsEnabled(context: common.Context): Promise<boolean> {
  const store = await openStore(context);
  const value = await store.get(hapticsEnabledKey, true);
  const enabled: boolean = value !== false;
  cachedHapticsEnabled = enabled;
  cachedHapticsLoaded = true;
  return enabled;
}

export async function saveHapticsEnabled(context: common.Context, enabled: boolean): Promise<void> {
  const store = await openStore(context);
  await store.put(hapticsEnabledKey, enabled);
  await store.flush();
  cachedHapticsEnabled = enabled;
  cachedHapticsLoaded = true;
}

export function peekHapticsEnabled(): boolean {
  return cachedHapticsEnabled;
}

export function isHapticsLoaded(): boolean {
  return cachedHapticsLoaded;
}

export function peekAutoCopyForegroundText(): boolean {
  return cachedAutoCopyForegroundText;
}

export function isAutoCopyForegroundTextLoaded(): boolean {
  return cachedAutoCopyLoaded;
}

export async function loadAutoSendClipboardOnForeground(context: common.Context): Promise<boolean> {
  const store = await openStore(context);
  const value = await store.get(autoSendClipboardKey, false);
  const enabled: boolean = value === true;
  cachedAutoSendClipboard = enabled;
  cachedAutoSendClipboardLoaded = true;
  return enabled;
}

export async function saveAutoSendClipboardOnForeground(context: common.Context, enabled: boolean,
  baselineChangeCount: number = -1): Promise<void> {
  const store = await openStore(context);
  await store.put(autoSendClipboardKey, enabled);
  if (enabled && baselineChangeCount >= 0) {
    await store.put(lastPasteboardChangeCountKey, baselineChangeCount);
    cachedLastPasteboardChangeCount = baselineChangeCount;
    cachedLastPasteboardCountLoaded = true;
  }
  await store.flush();
  cachedAutoSendClipboard = enabled;
  cachedAutoSendClipboardLoaded = true;
}

export async function loadLastPasteboardChangeCount(context: common.Context): Promise<number> {
  if (cachedLastPasteboardCountLoaded) {
    return cachedLastPasteboardChangeCount;
  }
  const store = await openStore(context);
  const value = await store.get(lastPasteboardChangeCountKey, -1);
  const changeCount: number = typeof value === 'number' ? value : -1;
  cachedLastPasteboardChangeCount = changeCount;
  cachedLastPasteboardCountLoaded = true;
  return changeCount;
}

export async function saveLastPasteboardChangeCount(context: common.Context, changeCount: number): Promise<void> {
  cachedLastPasteboardChangeCount = changeCount;
  cachedLastPasteboardCountLoaded = true;
  const store = await openStore(context);
  await store.put(lastPasteboardChangeCountKey, changeCount);
  await store.flush();
}

export function recordSelfWrittenPasteboard(context: common.Context | undefined, changeCount: number,
  content: string): void {
  lastSelfWrittenPasteboardText = content;
  lastSelfWrittenPasteboardCount = changeCount;
  if (changeCount >= 0) {
    cachedLastPasteboardChangeCount = changeCount;
    cachedLastPasteboardCountLoaded = true;
    if (context !== undefined) {
      saveLastPasteboardChangeCount(context, changeCount).catch((): void => {
      });
    }
  }
}

export function peekLastSelfWrittenPasteboardText(currentChangeCount: number = -1): string {
  // 当剪贴板版本号已前进且与本应用上次写入不一致时，或此前写入时未能获取版本号（-1），均清除旧抑制值。
  if (lastSelfWrittenPasteboardText.length > 0 &&
    (lastSelfWrittenPasteboardCount < 0 ||
      (currentChangeCount >= 0 && currentChangeCount !== lastSelfWrittenPasteboardCount))) {
    const suppressed = lastSelfWrittenPasteboardText;
    if (lastSelfWrittenPasteboardCount < 0) {
      lastSelfWrittenPasteboardText = '';
      lastSelfWrittenPasteboardCount = -1;
      return suppressed;
    }
    lastSelfWrittenPasteboardText = '';
    lastSelfWrittenPasteboardCount = -1;
  }
  return lastSelfWrittenPasteboardText;
}

function randomHex32(): string {
  const value = Math.floor(Math.random() * 0x100000000) >>> 0;
  return ('00000000' + value.toString(16)).slice(-8);
}

export async function loadOrCreateClientInstanceId(context: common.Context): Promise<string> {
  if (cachedClientInstanceId.length >= 12) {
    return cachedClientInstanceId;
  }
  const store = await openStore(context);
  const stored = await store.get(clientInstanceIdKey, '');
  if (typeof stored === 'string' && stored.length >= 12) {
    cachedClientInstanceId = stored;
    return cachedClientInstanceId;
  }
  const generated = 'hm-' + randomHex32() + randomHex32() + randomHex32();
  cachedClientInstanceId = generated;
  await store.put(clientInstanceIdKey, generated);
  await store.flush();
  return generated;
}

export function peekClientInstanceId(): string {
  return cachedClientInstanceId;
}

export function shortInstanceSuffix(instanceId: string): string {
  if (instanceId.length < 4) {
    return instanceId.toUpperCase();
  }
  return '#' + instanceId.slice(-4).toUpperCase();
}

export async function loadPairedComputerRecords(context: common.Context): Promise<PairedComputerRecord[]> {
  return await runExclusive(async (): Promise<PairedComputerRecord[]> => {
    return await readRecordsRaw(context);
  });
}

export async function updatePairedComputerMeta(context: common.Context, deviceId: string, deviceName: string,
  serverId: string, lastSeenMs: number): Promise<void> {
  await runExclusive(async (): Promise<void> => {
    const records = await readRecordsRaw(context);
    let changed = false;
    const next: PairedComputerRecord[] = [];
    for (let index = 0; index < records.length; index++) {
      const record = records[index];
      if (record.deviceId === deviceId) {
        const updated: PairedComputerRecord = {
          deviceId: record.deviceId,
          deviceName: deviceName.length > 0 ? deviceName : record.deviceName,
          address: record.address,
          port: record.port,
          serverId: serverId.length > 0 ? serverId : record.serverId,
          caDer: record.caDer,
          pin: record.pin,
          isDefault: record.isDefault,
          lastSeenMs,
          needsRepairing: record.needsRepairing === true
        };
        next.push(updated);
        changed = true;
      } else {
        next.push(record);
      }
    }
    if (changed) {
      await writeRecords(context, next);
    }
  });
}

export async function upsertPairedComputerRecord(context: common.Context,
  record: PairedComputerRecord): Promise<void> {
  await runExclusive(async (): Promise<void> => {
    const records = await readRecordsRaw(context);
    const next: PairedComputerRecord[] = [];
    let replaced = false;
    for (let index = 0; index < records.length; index++) {
      const existing = records[index];
      const sameDevice = existing.deviceId === record.deviceId;
      const sameServer = record.serverId.length > 0 && existing.serverId === record.serverId &&
        existing.pin === record.pin;
      if (sameDevice || sameServer) {
        if (!replaced) {
          const storedRecord: PairedComputerRecord = withRepairing(withDefault(record, record.isDefault), false);
          next.push(storedRecord);
          replaced = true;
        }
        if (existing.deviceId !== record.deviceId) {
          await removeStoredPairingByDevice(existing.deviceId).catch(() => {
          });
        }
      } else {
        next.push(record.isDefault ? withDefault(existing, false) : existing);
      }
    }
    if (!replaced) {
      if (record.isDefault) {
        for (let index = 0; index < next.length; index++) {
          next[index] = withDefault(next[index], false);
        }
      }
      next.push(withRepairing(record, false));
    }
    await writeRecords(context, next);
  });
}

export async function setDefaultPairedComputer(context: common.Context, deviceId: string): Promise<boolean> {
  return await runExclusive(async (): Promise<boolean> => {
    const records = await readRecordsRaw(context);
    let found = false;
    const next: PairedComputerRecord[] = [];
    for (let index = 0; index < records.length; index++) {
      const record = records[index];
      const isTarget = record.deviceId === deviceId;
      if (isTarget) {
        found = true;
      }
      next.push(withDefault(record, isTarget));
    }
    if (!found) {
      return false;
    }
    await writeRecords(context, next);
    await activateDefaultPairingByDevice(deviceId);
    return true;
  });
}

export async function removePairedComputerRecord(context: common.Context, deviceId: string): Promise<void> {
  await runExclusive(async (): Promise<void> => {
    const records = await readRecordsRaw(context);
    const removedDefault = records.some((record: PairedComputerRecord) => record.deviceId === deviceId &&
      record.isDefault);
    const next: PairedComputerRecord[] = [];
    for (let index = 0; index < records.length; index++) {
      const record = records[index];
      if (record.deviceId !== deviceId) {
        next.push(record);
      }
    }
    if (removedDefault && next.length > 0) {
      next[0] = withDefault(next[0], true);
      await activateDefaultPairingByDevice(next[0].deviceId);
    }
    await writeRecords(context, next);
    await removeStoredPairingByDevice(deviceId);
    invalidateSessionToken(deviceId);
  });
}

export async function markPairedComputerNeedsRepairing(context: common.Context, deviceId: string,
  needsRepairing: boolean): Promise<void> {
  await runExclusive(async (): Promise<void> => {
    const records = await readRecordsRaw(context);
    let changed = false;
    const next: PairedComputerRecord[] = [];
    for (let index = 0; index < records.length; index++) {
      const record = records[index];
      if (record.deviceId === deviceId) {
        next.push(withRepairing(record, needsRepairing));
        changed = true;
      } else {
        next.push(record);
      }
    }
    if (changed) {
      await writeRecords(context, next);
    }
  });
}

export async function updatePairedComputerEndpoint(context: common.Context, deviceId: string,
  newAddress: string, newPort: string): Promise<boolean> {
  if (!isWindowsEndpoint(newAddress, newPort)) {
    return false;
  }
  return await runExclusive(async (): Promise<boolean> => {
    const records = await readRecordsRaw(context);
    let found = false;
    let targetIsDefault = false;
    let updatedRecord: PairedComputerRecord | undefined = undefined;
    const next: PairedComputerRecord[] = [];
    for (let index = 0; index < records.length; index++) {
      const record = records[index];
      if (record.deviceId === deviceId) {
        const updated = withRepairing(withEndpoint(record, newAddress, newPort), false);
        updatedRecord = updated;
        targetIsDefault = record.isDefault;
        found = true;
        next.push(updated);
      } else {
        next.push(record);
      }
    }
    if (!found) {
      return false;
    }
    await writeRecords(context, next);
    if (updatedRecord !== undefined) {
      const stored = await loadStoredPairingByDevice(deviceId);
      if (stored !== undefined) {
        const preview: PairingPreview = {
          address: newAddress,
          port: newPort,
          caDer: stored.caDer,
          pin: stored.pin
        };
        const credential: PairingCredential = {
          deviceId: stored.deviceId,
          credential: stored.credential,
          privateKey: stored.privateKey
        };
        try {
          await savePairingForDevice(preview, credential, targetIsDefault);
        } catch (_) {
        }
        invalidateSessionToken(deviceId);
      }
    }
    return true;
  });
}

function withEndpoint(record: PairedComputerRecord, address: string, port: string): PairedComputerRecord {
  return {
    deviceId: record.deviceId,
    deviceName: record.deviceName,
    address,
    port,
    serverId: record.serverId,
    caDer: record.caDer,
    pin: record.pin,
    isDefault: record.isDefault,
    lastSeenMs: Date.now(),
    needsRepairing: record.needsRepairing === true
  };
}

function withRepairing(record: PairedComputerRecord, needsRepairing: boolean): PairedComputerRecord {
  return {
    deviceId: record.deviceId,
    deviceName: record.deviceName,
    address: record.address,
    port: record.port,
    serverId: record.serverId,
    caDer: record.caDer,
    pin: record.pin,
    isDefault: record.isDefault,
    lastSeenMs: record.lastSeenMs,
    needsRepairing
  };
}

function withDefault(record: PairedComputerRecord, isDefault: boolean): PairedComputerRecord {
  return {
    deviceId: record.deviceId,
    deviceName: record.deviceName,
    address: record.address,
    port: record.port,
    serverId: record.serverId,
    caDer: record.caDer,
    pin: record.pin,
    isDefault,
    lastSeenMs: record.lastSeenMs,
    needsRepairing: record.needsRepairing === true
  };
}
