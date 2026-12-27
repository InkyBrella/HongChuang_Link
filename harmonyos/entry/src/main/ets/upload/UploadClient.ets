/**
 * @file 上传客户端：与 Windows 端执行分块上传协议。
 * 按 1 MiB 粒度分块上传并携带 X-Chunk-Sha256 单块校验；分块失败时按退避序列
 * 重试并向远端对账已提交偏移，从断点继续；创建任务遇 409 孤儿冲突时自动清理
 * 远端滞留任务后重试；全程持有长时任务保活，退后台不中断传输。
 */
import { common } from '@kit.AbilityKit';
import { fileIo } from '@kit.CoreFileKit';
import { http } from '@kit.NetworkKit';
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
import { loadStoredPairing, loadStoredPairingByDevice, StoredPairing } from '../pairing/PairingAsset';
import { PairedResponse, pairedTransferRequest as uploadRequest } from '../pairing/PairingConnection';
import { saveUploadDraft } from './UploadDraftStore';
import { recordFileTransferHistory } from '../services/TransferHistoryStore';
import { isUploadIdentifier, readUploadChunk, sha256ChunkHex, tryActivateReadPermission, UploadDraft, validTransferChunkSize } from './UploadFile';

const uploadsPath = '/v1/uploads';
const backoffDelays: number[] = [300, 800, 1800];

export interface UploadControl {
  cancelled: boolean;
  pauseOnly?: boolean;
}

export class UploadCancelledError extends Error {
  constructor(message: string = '上传已取消。') {
    super(message);
    this.name = 'UploadCancelledError';
  }
}

export type UploadOutcomeKind = 'running' | 'completed' | 'cancelled' | 'error';

export interface ActiveUploadSnapshot {
  deviceId: string;
  draft: UploadDraft;
  confirmedOffset: number;
  offsetKnown: boolean;
  cancelling: boolean;
  status: string;
  active: boolean;
  outcome: UploadOutcomeKind;
  completedFileName: string;
}

export type ActiveUploadListener = (snapshot: ActiveUploadSnapshot) => void;

interface ActiveUploadEntry {
  deviceId: string;
  draft: UploadDraft;
  control: UploadControl;
  confirmedOffset: number;
  offsetKnown: boolean;
  cancelling: boolean;
  status: string;
  listeners: Set<ActiveUploadListener>;
}

const activeUploadsByDevice: Map<string, ActiveUploadEntry> = new Map<string, ActiveUploadEntry>();
const directUploadControls: Map<string, UploadControl> = new Map<string, UploadControl>();
const lastUploadNoticeByDevice: Map<string, ActiveUploadSnapshot> = new Map<string, ActiveUploadSnapshot>();

export function consumeLastUploadNotice(deviceId: string): ActiveUploadSnapshot | undefined {
  const notice = lastUploadNoticeByDevice.get(deviceId);
  if (notice !== undefined) {
    lastUploadNoticeByDevice.delete(deviceId);
  }
  return notice;
}

function buildUploadSnapshot(entry: ActiveUploadEntry, active: boolean, outcome: UploadOutcomeKind,
  completedFileName: string): ActiveUploadSnapshot {
  return {
    deviceId: entry.deviceId,
    draft: entry.draft,
    confirmedOffset: entry.confirmedOffset,
    offsetKnown: entry.offsetKnown,
    cancelling: entry.cancelling,
    status: entry.status,
    active: active,
    outcome: outcome,
    completedFileName: completedFileName
  };
}

function emitUploadSnapshot(entry: ActiveUploadEntry, snapshot: ActiveUploadSnapshot): void {
  const callbacks: ActiveUploadListener[] = [];
  entry.listeners.forEach((cb: ActiveUploadListener) => {
    callbacks.push(cb);
  });
  for (let i = 0; i < callbacks.length; i++) {
    try {
      callbacks[i](snapshot);
    } catch (_) {
    }
  }
}

export function hasActiveUpload(deviceId?: string): boolean {
  if (deviceId !== undefined && deviceId.length > 0) {
    return activeUploadsByDevice.has(deviceId) || directUploadControls.has(deviceId);
  }
  return activeUploadsByDevice.size > 0 || directUploadControls.size > 0;
}

export function getActiveUploadSnapshot(deviceId: string): ActiveUploadSnapshot | undefined {
  const entry = activeUploadsByDevice.get(deviceId);
  if (entry === undefined) {
    return undefined;
  }
  return buildUploadSnapshot(entry, true, 'running', '');
}

export function subscribeActiveUpload(deviceId: string, listener: ActiveUploadListener): () => void {
  const entry = activeUploadsByDevice.get(deviceId);
  if (entry === undefined) {
    return () => {};
  }
  entry.listeners.add(listener);
  return () => {
    entry.listeners.delete(listener);
  };
}

export function requestCancelActiveUpload(deviceId: string): boolean {
  const entry = activeUploadsByDevice.get(deviceId);
  if (entry !== undefined) {
    if (!entry.control.cancelled || entry.control.pauseOnly === true) {
      entry.control.pauseOnly = false;
      entry.control.cancelled = true;
      entry.cancelling = true;
      entry.status = '正在取消上传并清理电脑端任务…';
      emitUploadSnapshot(entry, buildUploadSnapshot(entry, true, 'running', ''));
    }
    return true;
  }
  const direct = directUploadControls.get(deviceId);
  if (direct !== undefined) {
    direct.pauseOnly = false;
    direct.cancelled = true;
    return true;
  }
  return false;
}

export function cancelAllActiveUploads(): void {
  const ids: string[] = [];
  activeUploadsByDevice.forEach((_entry: ActiveUploadEntry, key: string) => {
    ids.push(key);
  });
  directUploadControls.forEach((_ctrl: UploadControl, key: string) => {
    if (ids.indexOf(key) < 0) {
      ids.push(key);
    }
  });
  for (let i = 0; i < ids.length; i++) {
    requestCancelActiveUpload(ids[i]);
  }
}

/** 系统终止后台长时任务时安全挂起活动上传，保留本地草稿与电脑端断点，绝不删除已传分块。 */
export function pauseAllActiveUploadsForSystemCancel(): void {
  activeUploadsByDevice.forEach((entry: ActiveUploadEntry) => {
    if (!entry.control.cancelled) {
      entry.control.pauseOnly = true;
      entry.control.cancelled = true;
      entry.status = '系统已终止后台保活，上传已安全暂停，回前台点击「继续上传」即可续传。';
      emitUploadSnapshot(entry, buildUploadSnapshot(entry, true, 'running', ''));
    }
  });
  directUploadControls.forEach((ctrl: UploadControl) => {
    if (!ctrl.cancelled) {
      ctrl.pauseOnly = true;
      ctrl.cancelled = true;
    }
  });
}

let uploadBgCancelHookRegistered: boolean = false;
function ensureUploadBgCancelHookRegistered(): void {
  if (!uploadBgCancelHookRegistered) {
    uploadBgCancelHookRegistered = true;
    registerContinuousTaskCancelHandler(() => {
      pauseAllActiveUploadsForSystemCancel();
    });
  }
}

/**
 * 启动或附着到设备级单写入者后台上传任务：页面退出重进后仍可实时观测进度并取消传输。
 */
export function startOrAttachUpload(context: common.Context, draft: UploadDraft,
  traceChunks: boolean): ActiveUploadSnapshot {
  const existing = activeUploadsByDevice.get(draft.deviceId);
  if (existing !== undefined) {
    return buildUploadSnapshot(existing, true, 'running', '');
  }
  if (directUploadControls.has(draft.deviceId)) {
    return {
      deviceId: draft.deviceId,
      draft: draft,
      confirmedOffset: 0,
      offsetKnown: !draft.createAttempted,
      cancelling: false,
      status: '当前已有上传任务正在进行，请稍候或先取消。',
      active: false,
      outcome: 'error',
      completedFileName: ''
    };
  }
  ensureUploadBgCancelHookRegistered();
  lastUploadNoticeByDevice.delete(draft.deviceId);
  const entry: ActiveUploadEntry = {
    deviceId: draft.deviceId,
    draft: draft,
    control: { cancelled: false },
    confirmedOffset: 0,
    offsetKnown: !draft.createAttempted,
    cancelling: false,
    status: '正在上传…',
    listeners: new Set<ActiveUploadListener>()
  };
  activeUploadsByDevice.set(draft.deviceId, entry);
  runActiveUploadEntry(context, entry, traceChunks);
  return buildUploadSnapshot(entry, true, 'running', '');
}

async function safeClearUploadDraft(context: common.Context, deviceId: string): Promise<void> {
  try {
    await saveUploadDraft(context, undefined, deviceId);
  } catch (err) {
    hilog.warn(0x0000, 'HclUpload', 'upload_clear_draft_failed device=%{public}s err=%{public}s',
      deviceId, String(err));
  }
}

async function runActiveUploadEntry(context: common.Context, entry: ActiveUploadEntry,
  traceChunks: boolean): Promise<void> {
  let finalSnapshot: ActiveUploadSnapshot | undefined = undefined;
  try {
    const fileName = await sendUpload(entry.draft, (offset: number) => {
      entry.confirmedOffset = offset;
      entry.offsetKnown = true;
      emitUploadSnapshot(entry, buildUploadSnapshot(entry, true, 'running', ''));
    }, async () => {
      await saveUploadDraft(context, entry.draft);
    }, traceChunks, context, entry.control);
    // sendUpload 返回文件名即表示 Windows 已完成校验并落盘收件箱，即使末尾点击了取消也必须如实报告已完成。
    await safeClearUploadDraft(context, entry.draft.deviceId);
    await recordFileTransferHistory(
      context,
      'sent',
      fileName,
      entry.draft.metadata.size,
      entry.deviceId,
      '已送达电脑收件箱 · SHA-256 校验通过'
    ).catch((): void => {});
    entry.status = entry.control.cancelled
      ? `Windows 已完成校验并保存 ${fileName}（取消前已完成落盘）。`
      : `Windows 已校验并保存 ${fileName}。`;
    finalSnapshot = buildUploadSnapshot(entry, false, 'completed', fileName);
  } catch (error) {
    if ((entry.control.cancelled || error instanceof UploadCancelledError) && entry.control.pauseOnly === true) {
      entry.status = '系统已终止后台保活，上传已安全暂停，点击「继续上传」可从断点续传。';
      finalSnapshot = buildUploadSnapshot(entry, false, 'error', '');
    } else if (entry.control.cancelled || error instanceof UploadCancelledError) {
      let alreadyCompleted = false;
      try {
        await cancelUpload(entry.draft);
      } catch (cleanupErr) {
        const msg = cleanupErr instanceof Error ? cleanupErr.message : '';
        if (msg.indexOf('已收到文件') >= 0) {
          alreadyCompleted = true;
        }
        hilog.warn(0x0000, 'HclUpload', 'upload_cancel_remote_warn id=%{public}s err=%{public}s',
          entry.draft.uploadId, String(cleanupErr));
      }
      await safeClearUploadDraft(context, entry.draft.deviceId);
      if (alreadyCompleted) {
        entry.status = 'Windows 已收到并保存该文件（取消前已完成落盘）。';
        finalSnapshot = buildUploadSnapshot(entry, false, 'completed', entry.draft.metadata.fileName);
      } else {
        entry.status = '已取消上传。';
        finalSnapshot = buildUploadSnapshot(entry, false, 'cancelled', '');
      }
    } else {
      hilog.warn(0x0000, 'HclUpload', 'upload_failed id=%{public}s err=%{public}s',
        entry.draft.uploadId, String(error));
      entry.status = (error as Error).message || '上传中断，可重试。';
      finalSnapshot = buildUploadSnapshot(entry, false, 'error', '');
    }
  } finally {
    if (activeUploadsByDevice.get(entry.deviceId) === entry) {
      activeUploadsByDevice.delete(entry.deviceId);
    }
    entry.cancelling = false;
    if (finalSnapshot === undefined) {
      entry.status = '上传任务异常终止，请重试。';
      finalSnapshot = buildUploadSnapshot(entry, false, 'error', '');
    }
    if (entry.listeners.size === 0) {
      lastUploadNoticeByDevice.set(entry.deviceId, finalSnapshot);
    } else {
      emitUploadSnapshot(entry, finalSnapshot);
    }
    entry.listeners.clear();
  }
}

async function delayMsInterruptible(ms: number, control?: UploadControl): Promise<void> {
  const slice = 100;
  let elapsed = 0;
  while (elapsed < ms) {
    if (control !== undefined && control.cancelled) {
      return;
    }
    const step = Math.min(slice, ms - elapsed);
    await new Promise<void>((resolve) => {
      setTimeout(() => {
        resolve();
      }, step);
    });
    elapsed += step;
  }
}

interface UploadStatus {
  uploadId: string;
  state: string;
  committedOffset: number;
  chunkSize: number;
  fileName?: string;
}

interface UploadError {
  code?: string;
  activeUploadId?: string;
}

async function uploadConnection(deviceId: string): Promise<StoredPairing> {
  let pairing = await loadStoredPairingByDevice(deviceId);
  if (pairing === undefined) {
    pairing = await loadStoredPairing();
  }
  if (pairing === undefined || pairing.deviceId !== deviceId) {
    throw new Error('配对已更换，请重新选择要上传的文件。');
  }
  return pairing;
}

function uploadErrorCode(response: PairedResponse): string {
  if (typeof response.result === 'string') {
    try {
      const body = JSON.parse(response.result) as UploadError | null;
      if (body !== null && typeof body.code === 'string') {
        return body.code;
      }
    } catch (_) {
      // A health-only server may return a plain-text response.
    }
  }
  return '';
}

function uploadActiveConflictId(response: PairedResponse): string {
  if (typeof response.result === 'string') {
    try {
      const body = JSON.parse(response.result) as UploadError | null;
      if (body !== null && typeof body.activeUploadId === 'string' && isUploadIdentifier(body.activeUploadId)) {
        return body.activeUploadId;
      }
    } catch (_) {
      // 健康检查服务器可能返回纯文本响应，此处忽略解析失败。
    }
  }
  return '';
}

function uploadErrorMessage(response: PairedResponse): string {
  switch (uploadErrorCode(response)) {
    case 'unauthorized': return '设备凭证已失效，请重新配对。';
    case 'upload_in_progress': return 'Windows 当前有一项上传任务。';
    case 'upload_busy': return 'Windows 正在校验该上传任务，请稍候重试。';
    case 'upload_not_found': return 'Windows 找不到该上传任务。';
    case 'integrity_check_failed': return '文件校验失败。请取消这项任务并重新选择文件。';
    case 'chunk_integrity_check_failed': return '分块传输校验不一致，请继续上传以自动重传该分块。';
    case 'invalid_chunk_sha256': return '分块校验摘要格式无效。';
    case 'insufficient_storage': return 'Windows 收件目录空间不足，释放空间后可以重试。';
    default: return `Windows 返回 HTTP ${response.responseCode}。请确认收件服务正在运行。`;
  }
}

function readUploadStatus(response: PairedResponse, draft: UploadDraft): UploadStatus {
  if (response.responseCode !== http.ResponseCode.OK && response.responseCode !== http.ResponseCode.CREATED) {
    throw new Error(uploadErrorMessage(response));
  }
  if (typeof response.result === 'string') {
    try {
      const result = JSON.parse(response.result) as UploadStatus | null;
      if (result !== null && isUploadIdentifier(result.uploadId) &&
        (draft.uploadId === '' || result.uploadId === draft.uploadId) && validTransferChunkSize(result.chunkSize) &&
        Number.isSafeInteger(result.committedOffset) && result.committedOffset >= 0 &&
        result.committedOffset <= draft.metadata.size &&
        (result.committedOffset === draft.metadata.size || result.committedOffset % result.chunkSize === 0) &&
        (result.state === 'receiving' || result.state === 'cancelled' || result.state === 'failed' ||
          (result.state === 'completed' && result.committedOffset === draft.metadata.size &&
            typeof result.fileName === 'string' && result.fileName.length > 0))) {
        return result;
      }
    } catch (_) {
      // Unparseable or invalid responses use the same protocol error.
    }
  }
  throw new Error('Windows 返回了无效的上传状态。');
}

async function openUpload(pairing: StoredPairing, draft: UploadDraft, remember?: () => Promise<void>,
  allowEvictConflict: boolean = true): Promise<UploadStatus> {
  if (draft.uploadId !== '') {
    return readUploadStatus(await uploadRequest(pairing, http.RequestMethod.GET,
      `${uploadsPath}/${draft.uploadId}`), draft);
  }
  draft.createAttempted = true;
  if (remember !== undefined) {
    await remember();
  }
  let response = await uploadRequest(pairing, http.RequestMethod.POST, uploadsPath, JSON.stringify(draft.metadata));
  if (allowEvictConflict && response.responseCode === 409 && uploadErrorCode(response) === 'upload_in_progress') {
    // 远端滞留旧活动上传时，尽力清理后自动重试一次创建。
    const conflictId = uploadActiveConflictId(response);
    if (conflictId.length > 0) {
      try {
        await uploadRequest(pairing, http.RequestMethod.DELETE, `${uploadsPath}/${conflictId}`);
      } catch (_) {
        // 清理失败时继续重试创建，由后续状态解析兜底。
      }
      response = await uploadRequest(pairing, http.RequestMethod.POST, uploadsPath, JSON.stringify(draft.metadata));
    }
  }
  if ((response.responseCode >= 400 && response.responseCode < 500) || response.responseCode === 507) {
    draft.createAttempted = false;
    if (remember !== undefined) {
      await remember();
    }
  }
  const status = readUploadStatus(response, draft);
  draft.uploadId = status.uploadId;
  if (remember !== undefined) {
    await remember();
  }
  return status;
}

/**
 * 执行完整上传流程：打开/创建远端任务 → 分块循环（单块校验、退避重试与状态对账）
 * → complete 落盘；期间通过长时任务保活并持续回报 Windows 已确认的偏移量。
 */
export async function sendUpload(draft: UploadDraft, progress: (committedOffset: number) => void,
  remember: () => Promise<void>, traceChunks: boolean, context?: common.Context,
  control?: UploadControl): Promise<string> {
  const effectiveControl: UploadControl = control !== undefined ? control : { cancelled: false };
  const managedEntry = activeUploadsByDevice.get(draft.deviceId);
  const isManagedCaller = managedEntry !== undefined && managedEntry.control === effectiveControl;
  if (!isManagedCaller) {
    if (managedEntry !== undefined || directUploadControls.has(draft.deviceId)) {
      throw new Error('当前已有上传任务正在进行，请稍候或先取消。');
    }
    directUploadControls.set(draft.deviceId, effectiveControl);
  }
  const ownedDirectControl = !isManagedCaller;
  controlChannelManager().beginActiveTransfer();
  if (context !== undefined) {
    ensureUploadBgCancelHookRegistered();
    await beginTransferKeepAlive(context, '正在上传文件到电脑', draft.metadata.fileName);
  }
  try {
    if (effectiveControl.cancelled) {
      throw new UploadCancelledError();
    }
    const pairing = await uploadConnection(draft.deviceId);
    if (effectiveControl.cancelled) {
      throw new UploadCancelledError();
    }
    let status = await openUpload(pairing, draft, remember);
    if (effectiveControl.cancelled) {
      throw new UploadCancelledError();
    }
    const path = `${uploadsPath}/${draft.uploadId}`;
    progress(status.committedOffset);
    if (context !== undefined && draft.metadata.size > 0) {
      const pct = Math.min(100, Math.floor((status.committedOffset * 100) / draft.metadata.size));
      updateTransferKeepAliveProgress('正在上传文件到电脑', draft.metadata.fileName + ' · ' + String(pct) + '%',
        false, pct, draft.metadata.fileName)
        .catch(() => {
        });
    }
    if (status.state === 'receiving' && status.committedOffset < draft.metadata.size) {
      let file: fileIo.File;
      await tryActivateReadPermission(draft.uri);
      try {
        file = await fileIo.open(draft.uri, fileIo.OpenMode.READ_ONLY);
      } catch (_) {
        throw new Error('应用无法读取原文件，请重新选择原文件后继续。');
      }
      try {
        const stat = await fileIo.stat(file.fd);
        if (stat.size !== draft.metadata.size || stat.mtime !== draft.modifiedAt) {
          throw new Error('所选文件已变化，请重新选择内容一致的原文件后继续。');
        }
        while (status.committedOffset < draft.metadata.size && status.state === 'receiving') {
          if (effectiveControl.cancelled) {
            throw new UploadCancelledError();
          }
          const offset = status.committedOffset;
          const length = Math.min(status.chunkSize, draft.metadata.size - offset);
          const chunk = await readUploadChunk(file.fd, offset, length);
          if (effectiveControl.cancelled) {
            throw new UploadCancelledError();
          }
          const chunkSha256 = await sha256ChunkHex(chunk);
          if (effectiveControl.cancelled) {
            throw new UploadCancelledError();
          }
          const chunkHeaders: Record<string, string> = { 'X-Chunk-Sha256': chunkSha256 };
          if (traceChunks) {
            hilog.info(0x0000, 'HclUpload', 'upload_chunk_attempt id=%{public}s offset=%{public}s bytes=%{public}d',
              draft.uploadId, offset.toString(), chunk.byteLength);
          }
          let attempt = 0;
          while (true) {
            if (effectiveControl.cancelled) {
              throw new UploadCancelledError();
            }
            let response: PairedResponse | undefined;
            try {
              response = await uploadRequest(pairing, http.RequestMethod.PUT, `${path}/chunks/${offset}`, chunk,
                15000, 0, chunkHeaders);
            } catch (_) {
              response = undefined;
            }
            if (effectiveControl.cancelled) {
              throw new UploadCancelledError();
            }
            if (response !== undefined && response.responseCode === http.ResponseCode.OK) {
              status = readUploadStatus(response, draft);
              break;
            }
            if (response !== undefined && response.responseCode === 422 &&
              uploadErrorCode(response) !== 'chunk_integrity_check_failed') {
              status = readUploadStatus(response, draft);
              break;
            }
            if (response !== undefined && (response.responseCode === 401 ||
              response.responseCode === 404 ||
              response.responseCode === 507)) {
              status = readUploadStatus(response, draft);
              break;
            }
            let probed: PairedResponse | undefined;
            try {
              probed = await uploadRequest(pairing, http.RequestMethod.GET, path);
            } catch (_) {
              probed = undefined;
            }
            if (effectiveControl.cancelled) {
              throw new UploadCancelledError();
            }
            if (probed !== undefined) {
              status = readUploadStatus(probed, draft);
              if (status.committedOffset > offset || status.state !== 'receiving') {
                break;
              }
            }
            if (attempt >= backoffDelays.length) {
              throw new Error('网络波动导致分块上传多次重试仍未确认。点「继续上传」可从断点恢复。');
            }
            await delayMsInterruptible(backoffDelays[attempt], effectiveControl);
            attempt += 1;
          }
          progress(status.committedOffset);
          if (context !== undefined && draft.metadata.size > 0) {
            const pct = Math.min(100, Math.floor((status.committedOffset * 100) / draft.metadata.size));
            updateTransferKeepAliveProgress('正在上传文件到电脑', draft.metadata.fileName + ' · ' + String(pct) + '%',
              false, pct, draft.metadata.fileName)
              .catch(() => {
              });
          }
        }
      } finally {
        await fileIo.close(file);
      }
    }
    if (effectiveControl.cancelled) {
      throw new UploadCancelledError();
    }
    if (status.state === 'receiving') {
      status = readUploadStatus(await uploadRequest(pairing, http.RequestMethod.POST, `${path}/complete`,
        undefined, 120000), draft);
    }
    if (status.state === 'failed') {
      throw new Error('Windows 无法恢复该上传。请取消这项任务，再重新选择文件。');
    }
    if (status.state !== 'completed' || status.fileName === undefined) {
      throw new Error('该上传任务已停止。');
    }
    return status.fileName;
  } finally {
    if (ownedDirectControl && directUploadControls.get(draft.deviceId) === effectiveControl) {
      directUploadControls.delete(draft.deviceId);
    }
    controlChannelManager().endActiveTransfer();
    if (context !== undefined) {
      await endTransferKeepAlive(context);
    }
    if (isAbilityInBackground() && !controlChannelManager().hasActiveTransfer() && !isMultiDeviceKeepAliveRunning()) {
      controlChannelManager().suspendForBackground();
    }
  }
}

/** 取消远端上传任务，并要求 Windows 确认任务已进入 cancelled 状态（绝不误删其他 409 活动任务，亦不被 507 死锁）。 */
export async function cancelUpload(draft: UploadDraft): Promise<void> {
  if (!draft.createAttempted && draft.uploadId === '') {
    return;
  }
  const pairing = await uploadConnection(draft.deviceId);
  let status: UploadStatus;
  if (draft.uploadId === '') {
    // 尚未拿到 uploadId 时严禁触发 409 抢占删除；若遇 409/507/404 说明该草稿未占用远端任务，可直接放弃本地草稿。
    const probe = await uploadRequest(pairing, http.RequestMethod.POST, uploadsPath, JSON.stringify(draft.metadata));
    if (probe.responseCode === 409 || probe.responseCode === 507 || probe.responseCode === 404) {
      draft.createAttempted = false;
      return;
    }
    status = readUploadStatus(probe, draft);
    draft.uploadId = status.uploadId;
  } else {
    const getResp = await uploadRequest(pairing, http.RequestMethod.GET, `${uploadsPath}/${draft.uploadId}`);
    if (getResp.responseCode === 404) {
      return;
    }
    status = readUploadStatus(getResp, draft);
  }
  if (status.state === 'completed') {
    throw new Error('Windows 已收到文件。点「继续上传」查看落盘结果。');
  }
  if (status.state === 'cancelled') {
    return;
  }
  let response = await uploadRequest(pairing, http.RequestMethod.DELETE, `${uploadsPath}/${draft.uploadId}`);
  for (let retry = 0; retry < 2 && response.responseCode === 409 && uploadErrorCode(response) === 'upload_busy'; retry++) {
    await delayMsInterruptible(250);
    response = await uploadRequest(pairing, http.RequestMethod.DELETE, `${uploadsPath}/${draft.uploadId}`);
  }
  if (response.responseCode === 404) {
    return;
  }
  if (readUploadStatus(response, draft).state !== 'cancelled') {
    throw new Error('Windows 未确认取消上传。');
  }
}
