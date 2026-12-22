/**
 * @file 手机端文件发送与文件接收持久化历史记录仓库。
 * 职责：分别保存最近 50 条已发送到电脑的文件记录与从电脑接收保存的文件记录，支持监听刷新、单条移除与分类清空。
 */
import { common } from '@kit.AbilityKit';
import { preferences } from '@kit.ArkData';
import { loadPairedComputerRecords, PairedComputerRecord } from '../discovery/DeviceSettingsStore';

export type FileTransferDirection = 'sent' | 'received';

export interface FileTransferHistoryItem {
  id: string;
  direction: FileTransferDirection;
  fileName: string;
  size: number;
  deviceId: string;
  deviceName: string;
  completedAtMs: number;
  detailText: string;
}

interface StoredTransferHistoryEnvelope {
  items: FileTransferHistoryItem[];
}

export type TransferHistoryChangedListener = () => void;

const historyPrefName: string = 'hongchuang-link-transfer-history';
const sentHistoryKey: string = 'sent-files-history-v1';
const receivedHistoryKey: string = 'received-files-history-v1';
const maxHistoryItemsPerDirection: number = 50;

let cachedHistoryStore: preferences.Preferences | undefined = undefined;
let historyMutex: Promise<void> = Promise.resolve();
const historyListeners: TransferHistoryChangedListener[] = [];

function runHistoryExclusive<T>(work: () => Promise<T>): Promise<T> {
  const next: Promise<T> = historyMutex.then((): Promise<T> => work(), (): Promise<T> => work());
  historyMutex = next.then((): void => {}, (): void => {});
  return next;
}

async function openHistoryStore(context: common.Context): Promise<preferences.Preferences> {
  if (cachedHistoryStore === undefined) {
    cachedHistoryStore = await preferences.getPreferences(context, { name: historyPrefName });
  }
  return cachedHistoryStore;
}

function keyForDirection(direction: FileTransferDirection): string {
  return direction === 'sent' ? sentHistoryKey : receivedHistoryKey;
}

function notifyHistoryListeners(): void {
  for (let i = 0; i < historyListeners.length; i++) {
    try {
      historyListeners[i]();
    } catch (_) {
    }
  }
}

export function subscribeTransferHistoryChanged(cb: TransferHistoryChangedListener): void {
  if (historyListeners.indexOf(cb) < 0) {
    historyListeners.push(cb);
  }
}

export function unsubscribeTransferHistoryChanged(cb: TransferHistoryChangedListener): void {
  const idx = historyListeners.indexOf(cb);
  if (idx >= 0) {
    historyListeners.splice(idx, 1);
  }
}

function parseHistoryItems(raw: string, expectedDirection: FileTransferDirection): FileTransferHistoryItem[] {
  if (raw.length === 0 || raw.length > 200000) {
    return [];
  }
  let parsed: StoredTransferHistoryEnvelope | null = null;
  try {
    parsed = JSON.parse(raw) as StoredTransferHistoryEnvelope | null;
  } catch (_) {
    return [];
  }
  if (parsed === null || !Array.isArray(parsed.items)) {
    return [];
  }
  const result: FileTransferHistoryItem[] = [];
  for (let i = 0; i < parsed.items.length; i++) {
    const item = parsed.items[i];
    if (item !== null &&
      typeof item.id === 'string' && item.id.length > 0 &&
      typeof item.fileName === 'string' && item.fileName.length > 0 &&
      typeof item.size === 'number' && item.size >= 0 &&
      typeof item.deviceId === 'string' &&
      typeof item.deviceName === 'string' &&
      typeof item.completedAtMs === 'number' &&
      typeof item.detailText === 'string') {
      result.push({
        id: item.id,
        direction: expectedDirection,
        fileName: item.fileName,
        size: item.size,
        deviceId: item.deviceId,
        deviceName: item.deviceName.length > 0 ? item.deviceName : 'Windows 电脑',
        completedAtMs: item.completedAtMs,
        detailText: item.detailText
      });
    }
  }
  return result;
}

async function resolvePairedComputerName(context: common.Context, deviceId: string): Promise<string> {
  if (deviceId.length > 0) {
    try {
      const records: PairedComputerRecord[] = await loadPairedComputerRecords(context);
      for (let i = 0; i < records.length; i++) {
        if (records[i].deviceId === deviceId && records[i].deviceName.length > 0) {
          return records[i].deviceName;
        }
      }
      for (let i = 0; i < records.length; i++) {
        if (records[i].isDefault && records[i].deviceName.length > 0) {
          return records[i].deviceName;
        }
      }
    } catch (_) {
    }
  }
  return 'Windows 电脑';
}

function makeHistoryId(): string {
  const rand = Math.floor(Math.random() * 0x100000000) >>> 0;
  return 'th-' + String(Date.now()) + '-' + ('00000000' + rand.toString(16)).slice(-8);
}

export async function recordFileTransferHistory(
  context: common.Context,
  direction: FileTransferDirection,
  fileName: string,
  size: number,
  deviceId: string,
  detailText: string
): Promise<void> {
  if (fileName.trim().length === 0) {
    return;
  }
  const peerName: string = await resolvePairedComputerName(context, deviceId);
  const entry: FileTransferHistoryItem = {
    id: makeHistoryId(),
    direction: direction,
    fileName: fileName,
    size: size >= 0 ? size : 0,
    deviceId: deviceId,
    deviceName: peerName,
    completedAtMs: Date.now(),
    detailText: detailText
  };
  await runHistoryExclusive(async (): Promise<void> => {
    const store = await openHistoryStore(context);
    const key = keyForDirection(direction);
    const raw = await store.get(key, '');
    const items = typeof raw === 'string' ? parseHistoryItems(raw, direction) : [];
    items.unshift(entry);
    while (items.length > maxHistoryItemsPerDirection) {
      items.pop();
    }
    const envelope: StoredTransferHistoryEnvelope = { items: items };
    await store.put(key, JSON.stringify(envelope));
    await store.flush();
  });
  notifyHistoryListeners();
}

export async function loadFileTransferHistory(
  context: common.Context,
  direction: FileTransferDirection
): Promise<FileTransferHistoryItem[]> {
  return await runHistoryExclusive(async (): Promise<FileTransferHistoryItem[]> => {
    const store = await openHistoryStore(context);
    const raw = await store.get(keyForDirection(direction), '');
    return typeof raw === 'string' ? parseHistoryItems(raw, direction) : [];
  });
}

export async function removeFileTransferHistoryItem(
  context: common.Context,
  direction: FileTransferDirection,
  id: string
): Promise<void> {
  let changed: boolean = false;
  await runHistoryExclusive(async (): Promise<void> => {
    const store = await openHistoryStore(context);
    const key = keyForDirection(direction);
    const raw = await store.get(key, '');
    const items = typeof raw === 'string' ? parseHistoryItems(raw, direction) : [];
    const kept: FileTransferHistoryItem[] = [];
    for (let i = 0; i < items.length; i++) {
      if (items[i].id === id) {
        changed = true;
      } else {
        kept.push(items[i]);
      }
    }
    if (changed) {
      const envelope: StoredTransferHistoryEnvelope = { items: kept };
      await store.put(key, JSON.stringify(envelope));
      await store.flush();
    }
  });
  if (changed) {
    notifyHistoryListeners();
  }
}

export async function clearFileTransferHistory(
  context: common.Context,
  direction: FileTransferDirection
): Promise<void> {
  await runHistoryExclusive(async (): Promise<void> => {
    const store = await openHistoryStore(context);
    const envelope: StoredTransferHistoryEnvelope = { items: [] };
    await store.put(keyForDirection(direction), JSON.stringify(envelope));
    await store.flush();
  });
  notifyHistoryListeners();
}

export function formatTransferBytes(bytes: number): string {
  if (bytes < 1024) {
    return `${bytes} B`;
  }
  if (bytes < 1024 * 1024) {
    return `${(bytes / 1024).toFixed(1)} KB`;
  }
  if (bytes < 1024 * 1024 * 1024) {
    return `${(bytes / (1024 * 1024)).toFixed(2)} MB`;
  }
  return `${(bytes / (1024 * 1024 * 1024)).toFixed(2)} GB`;
}

export function formatTransferTime(ms: number): string {
  const date = new Date(ms);
  const pad = (n: number): string => (n < 10 ? '0' + String(n) : String(n));
  return `${pad(date.getMonth() + 1)}-${pad(date.getDate())} ${pad(date.getHours())}:${pad(date.getMinutes())}`;
}
