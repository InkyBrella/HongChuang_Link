/**
 * @file 反向分享下载任务模块。
 * 负责断点续传下载的草稿持久化与分块接收主流程：经
 * DocumentPickerMode.DOWNLOAD 直写用户选择的专属下载目录，临时数据
 * 落在最终文件同目录的 .part 文件中；下载时逐块校验分块 SHA-256 并
 * 增量计算全文件 SHA-256 形成双层校验，完成后通过同目录原子 rename
 * 落盘最终文件，实现零冗余拷贝。
 */
import { common } from '@kit.AbilityKit';
import { preferences } from '@kit.ArkData';
import { BusinessError } from '@kit.BasicServicesKit';
import { fileIo, fileUri, picker } from '@kit.CoreFileKit';
import { cryptoFramework } from '@kit.CryptoArchitectureKit';
import { hilog } from '@kit.PerformanceAnalysisKit';
import { controlChannelManager } from '../discovery/ControlChannelManager';
import {
  beginTransferKeepAlive,
  endTransferKeepAlive,
  isAbilityInBackground,
  isMultiDeviceKeepAliveRunning,
  registerContinuousTaskCancelHandler,
  updateTransferKeepAliveProgress
} from '../services/BackgroundTransferService';
import { isUploadIdentifier, sha256File } from '../upload/UploadFile';
import { recordFileTransferHistory } from '../services/TransferHistoryStore';
import { downloadBlock, DownloadOffer, downloadPairing, OfferChangedError, validDownloadOffer, verifyDownloadOffer } from './DownloadConnection';

const preferenceName = 'hongchuang-link-download';
const legacyDraftKey = 'active-download-v1';
const streamSliceSize = 1024 * 1024;
const flushChunkInterval = 4;
const noSpaceLeftCode = 13900025;
const downloadRetryDelaysMs: number[] = [300, 800, 1800];
const maxFilenameUtf8Bytes = 247; // 为同名冲突后缀 " (999)" 预留 8 字节，确保总文件名组件不超过 255 字节

function utf8ByteLengthOf(text: string): number {
  let bytes: number = 0;
  for (let i = 0; i < text.length; i++) {
    const code = text.charCodeAt(i);
    const next = i + 1 < text.length ? text.charCodeAt(i + 1) : 0;
    if (code <= 0x7F) {
      bytes += 1;
    } else if (code <= 0x7FF) {
      bytes += 2;
    } else if (code >= 0xD800 && code <= 0xDBFF && next >= 0xDC00 && next <= 0xDFFF) {
      bytes += 4;
      i += 1;
    } else {
      bytes += 3;
    }
  }
  return bytes;
}

function truncateToUtf8Bytes(text: string, maxBytes: number): string {
  if (maxBytes <= 0) {
    return '';
  }
  let bytes: number = 0;
  let end: number = 0;
  for (let i = 0; i < text.length; i++) {
    const code = text.charCodeAt(i);
    let step: number = 1;
    let charUnits: number = 1;
    const next = i + 1 < text.length ? text.charCodeAt(i + 1) : 0;
    if (code <= 0x7F) {
      step = 1;
    } else if (code <= 0x7FF) {
      step = 2;
    } else if (code >= 0xD800 && code <= 0xDBFF && next >= 0xDC00 && next <= 0xDFFF) {
      step = 4;
      charUnits = 2;
    } else {
      step = 3;
    }
    if (bytes + step > maxBytes) {
      break;
    }
    bytes += step;
    end = i + charUnits;
    if (charUnits === 2) {
      i += 1;
    }
  }
  return text.substring(0, end);
}

function sleepMs(ms: number): Promise<void> {
  return new Promise<void>((resolve) => {
    setTimeout(() => resolve(), ms);
  });
}

function isNonRetryableDownloadError(error: Object): boolean {
  if (error instanceof OfferChangedError) {
    return true;
  }
  const err = error as BusinessError;
  if (err !== undefined && err !== null && err.code === noSpaceLeftCode) {
    return true;
  }
  return false;
}

function draftKeyForDevice(deviceId: string): string {
  return 'active-download-v2-' + deviceId;
}

export interface DownloadDraft {
  deviceId: string;
  offer: DownloadOffer;
  offset: number;
  verified: boolean;
  targetDirPath?: string;
  partFilePath?: string;
}

export interface DownloadControl {
  cancelled: boolean;
  pauseOnly?: boolean;
}

export type DownloadStatusKind = 'info' | 'warning' | 'success';
export type DownloadOutcomeKind = 'running' | 'saved_direct' | 'verified' | 'cancelled' | 'error';

export interface ActiveDownloadSnapshot {
  deviceId: string;
  draft: DownloadDraft;
  savedBytes: number;
  cancelling: boolean;
  status: string;
  statusKind: DownloadStatusKind;
  active: boolean;
  outcome: DownloadOutcomeKind;
  savedFileName: string;
  shouldResetDraft: boolean;
  toastWarning: boolean;
}

export type ActiveDownloadListener = (snapshot: ActiveDownloadSnapshot) => void;

interface ActiveDownloadEntry {
  deviceId: string;
  draft: DownloadDraft;
  control: DownloadControl;
  partPath: string;
  savedBytes: number;
  cancelling: boolean;
  status: string;
  statusKind: DownloadStatusKind;
  listeners: Set<ActiveDownloadListener>;
}

const activeDownloadsByDevice: Map<string, ActiveDownloadEntry> = new Map<string, ActiveDownloadEntry>();
const activePartPaths: Set<string> = new Set<string>();
const lastDownloadNoticeByDevice: Map<string, ActiveDownloadSnapshot> = new Map<string, ActiveDownloadSnapshot>();

export function consumeLastDownloadNotice(deviceId: string): ActiveDownloadSnapshot | undefined {
  const notice = lastDownloadNoticeByDevice.get(deviceId);
  if (notice !== undefined) {
    lastDownloadNoticeByDevice.delete(deviceId);
  }
  return notice;
}

function buildDownloadSnapshot(entry: ActiveDownloadEntry, active: boolean, outcome: DownloadOutcomeKind,
  savedFileName: string, shouldResetDraft: boolean, toastWarning: boolean): ActiveDownloadSnapshot {
  return {
    deviceId: entry.deviceId,
    draft: entry.draft,
    savedBytes: entry.savedBytes,
    cancelling: entry.cancelling,
    status: entry.status,
    statusKind: entry.statusKind,
    active: active,
    outcome: outcome,
    savedFileName: savedFileName,
    shouldResetDraft: shouldResetDraft,
    toastWarning: toastWarning
  };
}

function emitDownloadSnapshot(entry: ActiveDownloadEntry, snapshot: ActiveDownloadSnapshot): void {
  const callbacks: ActiveDownloadListener[] = [];
  entry.listeners.forEach((cb: ActiveDownloadListener) => {
    callbacks.push(cb);
  });
  for (let i = 0; i < callbacks.length; i++) {
    try {
      callbacks[i](snapshot);
    } catch (_) {
    }
  }
}

export function getActiveDownloadSnapshot(deviceId: string): ActiveDownloadSnapshot | undefined {
  const entry = activeDownloadsByDevice.get(deviceId);
  if (entry === undefined) {
    return undefined;
  }
  return buildDownloadSnapshot(entry, true, 'running', '', false, false);
}

export function hasActiveDownload(deviceId?: string): boolean {
  if (deviceId !== undefined && deviceId.length > 0) {
    return activeDownloadsByDevice.has(deviceId);
  }
  return activeDownloadsByDevice.size > 0;
}

export function subscribeActiveDownload(deviceId: string, listener: ActiveDownloadListener): () => void {
  const entry = activeDownloadsByDevice.get(deviceId);
  if (entry === undefined) {
    return () => {};
  }
  entry.listeners.add(listener);
  return () => {
    entry.listeners.delete(listener);
  };
}

export function requestCancelActiveDownload(deviceId: string): boolean {
  const entry = activeDownloadsByDevice.get(deviceId);
  if (entry === undefined) {
    return false;
  }
  if (!entry.control.cancelled || entry.control.pauseOnly === true) {
    entry.control.pauseOnly = false;
    entry.control.cancelled = true;
    entry.cancelling = true;
    entry.status = '正在取消下载…';
    entry.statusKind = 'info';
    emitDownloadSnapshot(entry, buildDownloadSnapshot(entry, true, 'running', '', false, false));
  }
  return true;
}

export function cancelAllActiveDownloads(): void {
  const ids: string[] = [];
  activeDownloadsByDevice.forEach((_entry: ActiveDownloadEntry, key: string) => {
    ids.push(key);
  });
  for (let i = 0; i < ids.length; i++) {
    requestCancelActiveDownload(ids[i]);
  }
}

/** 系统终止后台长时任务时安全暂停活动下载，保留已落盘的 .part 与草稿供回前台续传。 */
export function pauseAllActiveDownloadsForSystemCancel(): void {
  activeDownloadsByDevice.forEach((entry: ActiveDownloadEntry) => {
    if (!entry.control.cancelled) {
      entry.control.pauseOnly = true;
      entry.control.cancelled = true;
      entry.status = '系统已终止后台保活，下载已安全暂停，回前台点击「继续下载」即可续传。';
      entry.statusKind = 'warning';
      emitDownloadSnapshot(entry, buildDownloadSnapshot(entry, true, 'running', '', false, false));
    }
  });
}

let downloadBgCancelHookRegistered: boolean = false;
function ensureDownloadBgCancelHookRegistered(): void {
  if (!downloadBgCancelHookRegistered) {
    downloadBgCancelHookRegistered = true;
    registerContinuousTaskCancelHandler(() => {
      pauseAllActiveDownloadsForSystemCancel();
    });
  }
}

/**
 * 启动单写入者后台下载任务，或直接附着到同一设备正在运行的下载实例，
 * 避免页面切换重建组件后并发打开同一 .part 文件造成截断损坏。
 */
export function startOrAttachDownload(context: common.Context, draft: DownloadDraft): ActiveDownloadSnapshot {
  const existing = activeDownloadsByDevice.get(draft.deviceId);
  if (existing !== undefined) {
    return buildDownloadSnapshot(existing, true, 'running', '', false, false);
  }
  const partPath = resolvePartPath(context, draft);
  if (activePartPaths.has(partPath)) {
    return {
      deviceId: draft.deviceId,
      draft: draft,
      savedBytes: draft.offset,
      cancelling: false,
      status: '当前已有下载任务正在写入该临时文件，请等待其完成或先取消。',
      statusKind: 'warning',
      active: false,
      outcome: 'error',
      savedFileName: '',
      shouldResetDraft: false,
      toastWarning: true
    };
  }
  draft.partFilePath = partPath;
  ensureDownloadBgCancelHookRegistered();
  lastDownloadNoticeByDevice.delete(draft.deviceId);
  const entry: ActiveDownloadEntry = {
    deviceId: draft.deviceId,
    draft: draft,
    control: { cancelled: false },
    partPath: partPath,
    savedBytes: draft.offset,
    cancelling: false,
    status: '正在下载…',
    statusKind: 'info',
    listeners: new Set<ActiveDownloadListener>()
  };
  activeDownloadsByDevice.set(draft.deviceId, entry);
  activePartPaths.add(partPath);
  runActiveDownloadEntry(context, entry);
  return buildDownloadSnapshot(entry, true, 'running', '', false, false);
}

async function runActiveDownloadEntry(context: common.Context, entry: ActiveDownloadEntry): Promise<void> {
  let finalSnapshot: ActiveDownloadSnapshot | undefined = undefined;
  try {
    const directSavedName = await receiveDownload(context, entry.draft, entry.control, (offset: number) => {
      entry.savedBytes = offset;
      emitDownloadSnapshot(entry, buildDownloadSnapshot(entry, true, 'running', '', false, false));
    });
    if (directSavedName !== undefined && directSavedName.length > 0) {
      // 文件已通过原子重命名真实落盘至下载目录，如实回报成功而非误报「已取消」。
      await recordFileTransferHistory(
        context,
        'received',
        directSavedName,
        entry.draft.offer.size,
        entry.deviceId,
        '已保存至手机下载目录 · SHA-256 校验通过'
      ).catch((): void => {});
      entry.status = entry.control.cancelled
        ? 'SHA-256 校验通过，取消前已保存至下载目录：' + directSavedName
        : 'SHA-256 校验通过，已直接保存至下载目录：' + directSavedName;
      entry.statusKind = 'success';
      finalSnapshot = buildDownloadSnapshot(entry, false, 'saved_direct', directSavedName, true, false);
    } else if (entry.control.cancelled && entry.control.pauseOnly === true) {
      entry.status = '系统已终止后台保活，下载已安全暂停，点击「继续下载」可从断点续传。';
      entry.statusKind = 'warning';
      finalSnapshot = buildDownloadSnapshot(entry, false, 'error', '', false, false);
    } else if (entry.control.cancelled) {
      try {
        await clearDownloadInternal(context, entry.draft, entry.partPath);
        entry.status = '已取消下载。';
        entry.statusKind = 'info';
        finalSnapshot = buildDownloadSnapshot(entry, false, 'cancelled', '', true, false);
      } catch (_) {
        entry.status = '暂时无法清理下载任务，请重试取消。';
        entry.statusKind = 'warning';
        finalSnapshot = buildDownloadSnapshot(entry, false, 'error', '', false, false);
      }
    } else {
      entry.status = 'SHA-256 校验通过。请选择保存位置。';
      entry.statusKind = 'success';
      finalSnapshot = buildDownloadSnapshot(entry, false, 'verified', '', false, false);
    }
  } catch (error) {
    hilog.warn(0x0000, 'HclDownload', 'download_failed device=%{public}s err=%{public}s',
      entry.deviceId, String(error));
    if (!entry.control.cancelled && error instanceof OfferChangedError) {
      try {
        await clearDownloadInternal(context, entry.draft, entry.partPath);
        entry.status = `分享已失效：「${entry.draft.offer.fileName}」已被电脑端取消或更换，请重新查找分享。`;
        entry.statusKind = 'warning';
        finalSnapshot = buildDownloadSnapshot(entry, false, 'error', '', true, true);
      } catch (_) {
        entry.status = '暂时无法清理下载任务，请重试取消。';
        entry.statusKind = 'warning';
        finalSnapshot = buildDownloadSnapshot(entry, false, 'error', '', false, false);
      }
    } else if (entry.control.cancelled && entry.control.pauseOnly === true) {
      entry.status = '系统已终止后台保活，下载已安全暂停，点击「继续下载」可从断点续传。';
      entry.statusKind = 'warning';
      finalSnapshot = buildDownloadSnapshot(entry, false, 'error', '', false, false);
    } else if (entry.control.cancelled) {
      try {
        await clearDownloadInternal(context, entry.draft, entry.partPath);
        entry.status = '已取消下载。';
        entry.statusKind = 'info';
        finalSnapshot = buildDownloadSnapshot(entry, false, 'cancelled', '', true, false);
      } catch (_) {
        entry.status = '暂时无法清理下载任务，请重试取消。';
        entry.statusKind = 'warning';
        finalSnapshot = buildDownloadSnapshot(entry, false, 'error', '', false, false);
      }
    } else if ((error as BusinessError).code === noSpaceLeftCode) {
      entry.status = '手机存储空间不足。释放空间后可继续下载。';
      entry.statusKind = 'warning';
      finalSnapshot = buildDownloadSnapshot(entry, false, 'error', '', false, false);
    } else {
      entry.status = (error as Error).message || '下载中断，可继续下载。';
      entry.statusKind = 'warning';
      finalSnapshot = buildDownloadSnapshot(entry, false, 'error', '', false, false);
    }
  } finally {
    if (activeDownloadsByDevice.get(entry.deviceId) === entry) {
      activeDownloadsByDevice.delete(entry.deviceId);
    }
    activePartPaths.delete(entry.partPath);
    entry.cancelling = false;
    if (finalSnapshot === undefined) {
      entry.status = '下载任务异常终止，请重试。';
      entry.statusKind = 'warning';
      finalSnapshot = buildDownloadSnapshot(entry, false, 'error', '', false, false);
    }
    if (entry.listeners.size === 0) {
      lastDownloadNoticeByDevice.set(entry.deviceId, finalSnapshot);
    } else {
      emitDownloadSnapshot(entry, finalSnapshot);
    }
    entry.listeners.clear();
  }
}

function parseDownloadDraftPayload(saved: string): DownloadDraft | undefined {
  if (typeof saved !== 'string' || saved === '' || saved.length > 524288) {
    return undefined;
  }
  const draft = JSON.parse(saved) as DownloadDraft | null;
  if (draft === null || !isUploadIdentifier(draft.deviceId) || !draft.offer || !validDownloadOffer(draft.offer) ||
    typeof draft.verified !== 'boolean' || !Number.isSafeInteger(draft.offset) || draft.offset < 0 ||
    draft.offset > draft.offer.size || (draft.offset !== draft.offer.size && (draft.verified || draft.offset % draft.offer.chunkSize !== 0))) {
    return undefined;
  }
  if (draft.targetDirPath !== undefined && typeof draft.targetDirPath !== 'string') {
    return undefined;
  }
  if (draft.partFilePath !== undefined && typeof draft.partFilePath !== 'string') {
    return undefined;
  }
  return draft;
}

/**
 * 从首选项按设备分槽加载下载草稿（支持从旧全局键平滑迁移），并严格校验元数据一致性。
 */
export async function loadDownloadDraft(context: common.Context, deviceId: string): Promise<DownloadDraft | undefined> {
  if (!isUploadIdentifier(deviceId)) {
    return undefined;
  }
  const storage = await preferences.getPreferences(context, { name: preferenceName });
  const key = draftKeyForDevice(deviceId);
  let saved = await storage.get(key, '');
  if (saved === '') {
    const legacySaved = await storage.get(legacyDraftKey, '');
    if (legacySaved !== '' && typeof legacySaved === 'string') {
      let legacyDraft: DownloadDraft | undefined = undefined;
      try {
        legacyDraft = parseDownloadDraftPayload(legacySaved);
      } catch (_) {
        legacyDraft = undefined;
      }
      if (legacyDraft !== undefined && legacyDraft.deviceId === deviceId) {
        await storage.put(key, legacySaved);
        await storage.delete(legacyDraftKey);
        await storage.flush();
        saved = legacySaved;
      }
    }
  }
  if (saved === '') {
    return undefined;
  }
  if (typeof saved !== 'string' || saved.length > 524288) {
    throw new Error('Invalid download draft preference');
  }
  const draft = parseDownloadDraftPayload(saved);
  if (draft === undefined) {
    throw new Error('Invalid download draft preference');
  }
  return draft.deviceId === deviceId ? draft : undefined;
}

/**
 * 按设备分槽持久化或清除下载草稿。
 */
export async function saveDownloadDraft(context: common.Context, draft: DownloadDraft | undefined,
  deviceId?: string): Promise<void> {
  const storage = await preferences.getPreferences(context, { name: preferenceName });
  if (draft !== undefined) {
    await storage.put(draftKeyForDevice(draft.deviceId), JSON.stringify(draft));
    const legacySaved = await storage.get(legacyDraftKey, '');
    if (legacySaved !== '' && typeof legacySaved === 'string') {
      try {
        const legacyDraft = parseDownloadDraftPayload(legacySaved);
        if (legacyDraft !== undefined && legacyDraft.deviceId === draft.deviceId) {
          await storage.delete(legacyDraftKey);
        }
      } catch (_) {
      }
    }
  } else if (deviceId !== undefined && deviceId.length > 0) {
    await storage.delete(draftKeyForDevice(deviceId));
    const legacySaved = await storage.get(legacyDraftKey, '');
    if (legacySaved !== '' && typeof legacySaved === 'string') {
      try {
        const legacyDraft = parseDownloadDraftPayload(legacySaved);
        if (legacyDraft !== undefined && legacyDraft.deviceId === deviceId) {
          await storage.delete(legacyDraftKey);
        }
      } catch (_) {
      }
    }
  } else {
    await storage.delete(legacyDraftKey);
  }
  await storage.flush();
}

/**
 * 以下载模式唤起文档选择器，获取可直写的专属下载目录。
 */
export async function acquireDirectDownloadDirectory(context: common.Context): Promise<string | undefined> {
  try {
    const options = new picker.DocumentSaveOptions();
    options.pickerMode = picker.DocumentPickerMode.DOWNLOAD;
    const uris = await new picker.DocumentViewPicker(context).save(options);
    if (uris.length > 0 && uris[0].length > 0) {
      return new fileUri.FileUri(uris[0]).path;
    }
  } catch (_) {
    return undefined;
  }
  return undefined;
}

function resolvePartPath(context: common.Context, draft: DownloadDraft): string {
  if (draft.partFilePath !== undefined && draft.partFilePath.length > 0) {
    return draft.partFilePath;
  }
  // 使用固定短文件名避免超长 UTF-8 文件名叠加 .part 后缀后超出 255 字节文件系统组件限制。
  const shortId = draft.offer.offerId.substring(0, 12);
  if (draft.targetDirPath !== undefined && draft.targetDirPath.length > 0) {
    return `${draft.targetDirPath}/.dl-${shortId}.part`;
  }
  return `${context.filesDir}/download-${draft.deviceId}-${shortId}.part`;
}

function chooseUniqueFinalPath(dirPath: string, fileName: string): string {
  let stem = fileName;
  let extension = '';
  const dotIndex = fileName.lastIndexOf('.');
  if (dotIndex > 0 && dotIndex < fileName.length - 1) {
    stem = fileName.substring(0, dotIndex);
    extension = fileName.substring(dotIndex);
  }
  const extBytes = utf8ByteLengthOf(extension);
  const safeExt = extBytes > 64 ? truncateToUtf8Bytes(extension, 64) : extension;
  const maxStemBytes = Math.max(1, maxFilenameUtf8Bytes - utf8ByteLengthOf(safeExt));
  const safeStem = truncateToUtf8Bytes(stem, maxStemBytes);
  const safeName = `${safeStem}${safeExt}`;
  const direct = `${dirPath}/${safeName}`;
  if (!fileIo.accessSync(direct)) {
    return direct;
  }
  let candidate = direct;
  for (let i = 1; i <= 999; i++) {
    candidate = `${dirPath}/${safeStem} (${i})${safeExt}`;
    if (!fileIo.accessSync(candidate)) {
      return candidate;
    }
  }
  return candidate;
}

function basenameOf(path: string): string {
  const index = path.lastIndexOf('/');
  return index >= 0 ? path.substring(index + 1) : path;
}

function toHex(data: Uint8Array): string {
  let hex = '';
  for (let i = 0; i < data.length; i++) {
    hex += data[i].toString(16).padStart(2, '0');
  }
  return hex;
}

async function sha256HexOfBuffer(data: ArrayBuffer): Promise<string> {
  const md = cryptoFramework.createMd('SHA256');
  await md.update({ data: new Uint8Array(data) });
  const digest = await md.digest();
  return toHex(digest.data);
}

async function recordDownload(context: common.Context, draft: DownloadDraft, offset: number, verified: boolean): Promise<void> {
  const staged: DownloadDraft = { deviceId: draft.deviceId, offer: draft.offer, offset, verified };
  if (draft.targetDirPath !== undefined) {
    staged.targetDirPath = draft.targetDirPath;
  }
  if (draft.partFilePath !== undefined) {
    staged.partFilePath = draft.partFilePath;
  }
  await saveDownloadDraft(context, staged);
  draft.offset = offset;
  draft.verified = verified;
}

async function verifyDownloadedFile(file: fileIo.File, offer: DownloadOffer): Promise<void> {
  const info = await fileIo.stat(file.fd);
  if (info.size !== offer.size || await sha256File(file.fd, offer.size) !== offer.sha256) {
    throw new Error('下载文件的长度或 SHA-256 校验失败，请取消后重新下载。');
  }
}

async function feedWholeDigest(md: cryptoFramework.Md, file: fileIo.File, endOffset: number,
  control: DownloadControl): Promise<void> {
  let fed = 0;
  while (fed < endOffset) {
    if (control.cancelled) {
      return;
    }
    const sliceLength = Math.min(streamSliceSize, endOffset - fed);
    const slice = new ArrayBuffer(sliceLength);
    fileIo.lseek(file.fd, fed, fileIo.WhenceType.SEEK_SET);
    let read = await fileIo.read(file.fd, slice);
    while (read < sliceLength) {
      if (control.cancelled) {
        return;
      }
      const remaining = new ArrayBuffer(sliceLength - read);
      const count = await fileIo.read(file.fd, remaining);
      if (count <= 0) {
        throw new Error('读取已下载数据失败，请取消后重新下载。');
      }
      new Uint8Array(slice).set(new Uint8Array(remaining, 0, count), read);
      read += count;
    }
    await md.update({ data: new Uint8Array(slice) });
    fed += sliceLength;
  }
}

/**
 * 分块接收主流程：复核分享、逐块哈希校验落盘、双层 SHA-256 验证，
 * 直写目录下经同目录原子重命名产出最终文件。
 */
export async function receiveDownload(context: common.Context, draft: DownloadDraft, control: DownloadControl,
  progress: (offset: number) => void): Promise<string | undefined> {
  controlChannelManager().beginActiveTransfer();
  await beginTransferKeepAlive(context, '正在接收电脑分享文件', draft.offer.fileName);
  try {
    const pairing = await downloadPairing(draft.deviceId);
    await verifyDownloadOffer(pairing, draft.offer);
    if (control.cancelled) {
      return undefined;
    }
    const partFilePath = resolvePartPath(context, draft);
    draft.partFilePath = partFilePath;
    const file = await fileIo.open(partFilePath, fileIo.OpenMode.READ_WRITE | fileIo.OpenMode.CREATE);
    let closed = false;
    try {
      if (control.cancelled) {
        return undefined;
      }
      const info = await fileIo.stat(file.fd);
      if (control.cancelled) {
        return undefined;
      }
      if (info.size < draft.offset) {
        await recordDownload(context, draft, 0, false);
      }
      if (info.size !== draft.offset) {
        await fileIo.truncate(file.fd, draft.offset);
        await fileIo.fsync(file.fd);
      }
      progress(draft.offset);
      const wholeMd = cryptoFramework.createMd('SHA256');
      if (draft.offset > 0) {
        await feedWholeDigest(wholeMd, file, draft.offset, control);
        if (control.cancelled) {
          return undefined;
        }
      }
      let chunksSinceFlush = 0;
      while (draft.offset < draft.offer.size && !control.cancelled) {
        const chunkIndex = Math.floor(draft.offset / draft.offer.chunkSize);
        let block: ArrayBuffer | undefined = undefined;
        let lastChunkError: Object | undefined = undefined;
        for (let attempt = 0; attempt <= downloadRetryDelaysMs.length && !control.cancelled; attempt++) {
          try {
            const candidate = await downloadBlock(pairing, draft.offer, draft.offset);
            if (control.cancelled) {
              return undefined;
            }
            if (draft.offer.chunkSha256 !== undefined && chunkIndex < draft.offer.chunkSha256.length) {
              const blockHash = await sha256HexOfBuffer(candidate);
              if (blockHash !== draft.offer.chunkSha256[chunkIndex]) {
                throw new Error('下载分块 SHA-256 校验失败，正在重试。');
              }
            }
            block = candidate;
            lastChunkError = undefined;
            break;
          } catch (chunkErr) {
            lastChunkError = chunkErr as Object;
            if (control.cancelled || isNonRetryableDownloadError(lastChunkError) ||
              attempt >= downloadRetryDelaysMs.length) {
              break;
            }
            hilog.warn(0x0227, 'HclDownload', 'chunk %{public}d attempt %{public}d failed, retrying: %{public}s',
              chunkIndex, attempt + 1, String(lastChunkError));
            await sleepMs(downloadRetryDelaysMs[attempt]);
          }
        }
        if (control.cancelled) {
          return undefined;
        }
        if (block === undefined) {
          if (lastChunkError instanceof Error) {
            throw lastChunkError;
          }
          throw new Error(lastChunkError !== undefined ? String(lastChunkError) : '下载分块失败，请重试继续下载。');
        }
        fileIo.lseek(file.fd, draft.offset, fileIo.WhenceType.SEEK_SET);
        const written = await fileIo.write(file.fd, block);
        if (written !== block.byteLength) {
          throw new Error('写入未完成，请检查手机剩余空间后继续。');
        }
        await wholeMd.update({ data: new Uint8Array(block) });
        draft.offset += written;
        chunksSinceFlush += 1;
        if (chunksSinceFlush >= flushChunkInterval || draft.offset >= draft.offer.size) {
          await fileIo.fsync(file.fd);
          await recordDownload(context, draft, draft.offset, false);
          chunksSinceFlush = 0;
        }
        progress(draft.offset);
        if (draft.offer.size > 0) {
          const pct = Math.min(100, Math.floor((draft.offset * 100) / draft.offer.size));
          updateTransferKeepAliveProgress('正在接收电脑分享文件', draft.offer.fileName + ' · ' + String(pct) + '%',
            false, pct, draft.offer.fileName)
            .catch(() => {
            });
        }
      }
      if (!control.cancelled) {
        const wholeDigest = (await wholeMd.digest()).data;
        const finalSize = (await fileIo.stat(file.fd)).size;
        if (toHex(wholeDigest) !== draft.offer.sha256 || finalSize !== draft.offer.size) {
          await fileIo.close(file);
          closed = true;
          try {
            await fileIo.unlink(partFilePath);
          } catch (_) {}
          await saveDownloadDraft(context, undefined, draft.deviceId);
          draft.offset = 0;
          draft.verified = false;
          throw new Error('下载文件的长度或 SHA-256 校验失败，请取消后重新下载。');
        }
        await fileIo.fsync(file.fd);
        await fileIo.close(file);
        closed = true;
        if (control.cancelled) {
          return undefined;
        }
        if (draft.targetDirPath !== undefined && draft.targetDirPath.length > 0) {
          const finalPath = chooseUniqueFinalPath(draft.targetDirPath, draft.offer.fileName);
          await fileIo.rename(partFilePath, finalPath);
          await saveDownloadDraft(context, undefined, draft.deviceId);
          return basenameOf(finalPath);
        }
        await recordDownload(context, draft, draft.offset, true);
      }
      return undefined;
    } finally {
      if (!closed) {
        try {
          await fileIo.close(file);
        } catch (_) {
        }
      }
    }
  } finally {
    controlChannelManager().endActiveTransfer();
    await endTransferKeepAlive(context);
    if (isAbilityInBackground() && !controlChannelManager().hasActiveTransfer() && !isMultiDeviceKeepAliveRunning()) {
      controlChannelManager().suspendForBackground();
    }
  }
}

/**
 * 将校验通过的 .part 临时文件复制保存到用户指定位置。
 */
export async function saveDownloadedFile(context: common.Context, draft: DownloadDraft, uri: string): Promise<void> {
  const source = await fileIo.open(resolvePartPath(context, draft), fileIo.OpenMode.READ_ONLY);
  try {
    if (!draft.verified) {
      await verifyDownloadedFile(source, draft.offer);
    }
    fileIo.lseek(source.fd, 0, fileIo.WhenceType.SEEK_SET);
    const target = await fileIo.open(uri, fileIo.OpenMode.WRITE_ONLY | fileIo.OpenMode.TRUNC);
    try {
      await fileIo.copyFile(source.fd, target.fd);
      if ((await fileIo.stat(target.fd)).size !== draft.offer.size) {
        throw new Error('保存后的文件长度不正确。');
      }
      await fileIo.fsync(target.fd);
    } catch (error) {
      try {
        await fileIo.close(target);
      } catch (_) {}
      try {
        await fileIo.unlink(new fileUri.FileUri(uri).path);
      } catch (_) {}
      throw (error instanceof Error ? error : new Error('保存未完成，请检查保存位置后重试。'));
    }
    await fileIo.close(target);
  } finally {
    await fileIo.close(source);
  }
}

/**
 * 清理 .part 临时文件并清除下载草稿。
 */
export async function clearDownload(context: common.Context, draft?: DownloadDraft): Promise<void> {
  await clearDownloadInternal(context, draft, '');
}

async function clearDownloadInternal(context: common.Context, draft: DownloadDraft | undefined,
  ownedActivePath: string): Promise<void> {
  const paths: string[] = [];
  const legacySandboxPath = `${context.filesDir}/download.part`;
  if (draft !== undefined) {
    const resolved = resolvePartPath(context, draft);
    if (resolved.length > 0 && (!activePartPaths.has(resolved) || resolved === ownedActivePath)) {
      paths.push(resolved);
    }
  } else if (!activePartPaths.has(legacySandboxPath) || legacySandboxPath === ownedActivePath) {
    paths.push(legacySandboxPath);
  }
  for (let i = 0; i < paths.length; i++) {
    try {
      await fileIo.unlink(paths[i]);
    } catch (error) {
      if ((error as BusinessError).code !== 13900002) {
        throw new Error('无法清理下载的临时文件。');
      }
    }
  }
  await saveDownloadDraft(context, undefined, draft !== undefined ? draft.deviceId : undefined);
}
