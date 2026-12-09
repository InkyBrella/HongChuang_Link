import { common } from '@kit.AbilityKit';
import { preferences } from '@kit.ArkData';
import { BusinessError } from '@kit.BasicServicesKit';
import { fileIo } from '@kit.CoreFileKit';
import { controlChannelManager } from '../discovery/ControlChannelManager';
import { isUploadIdentifier, sha256File } from '../upload/UploadFile';
import { downloadBlock, DownloadOffer, downloadPairing, validDownloadOffer, verifyDownloadOffer } from './DownloadConnection';

const preferenceName = 'lan-file-transfer-download';
const draftKey = 'active-download-v1';

export interface DownloadDraft {
  deviceId: string;
  offer: DownloadOffer;
  offset: number;
  verified: boolean;
}

export interface DownloadControl {
  cancelled: boolean;
}

export async function loadDownloadDraft(context: common.Context, deviceId: string): Promise<DownloadDraft | undefined> {
  const storage = await preferences.getPreferences(context, { name: preferenceName });
  const saved = await storage.get(draftKey, '');
  if (saved === '') {
    return undefined;
  }
  if (typeof saved !== 'string' || saved.length > 8192) {
    throw new Error('Invalid download draft preference');
  }
  const draft = JSON.parse(saved) as DownloadDraft | null;
  if (draft === null || !isUploadIdentifier(draft.deviceId) || !draft.offer || !validDownloadOffer(draft.offer) ||
    typeof draft.verified !== 'boolean' || !Number.isSafeInteger(draft.offset) || draft.offset < 0 ||
    draft.offset > draft.offer.size || (draft.offset !== draft.offer.size && (draft.verified || draft.offset % draft.offer.chunkSize !== 0))) {
    throw new Error('Invalid download draft preference');
  }
  return draft.deviceId === deviceId ? draft : undefined;
}

export async function saveDownloadDraft(context: common.Context, draft: DownloadDraft | undefined): Promise<void> {
  const storage = await preferences.getPreferences(context, { name: preferenceName });
  if (draft === undefined) {
    await storage.delete(draftKey);
  } else {
    await storage.put(draftKey, JSON.stringify(draft));
  }
  await storage.flush();
}

function partPath(context: common.Context): string {
  return `${context.filesDir}/download.part`;
}

async function recordDownload(context: common.Context, draft: DownloadDraft, offset: number, verified: boolean): Promise<void> {
  const staged: DownloadDraft = { deviceId: draft.deviceId, offer: draft.offer, offset, verified };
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

export async function receiveDownload(context: common.Context, draft: DownloadDraft, control: DownloadControl,
  progress: (offset: number) => void): Promise<void> {
  controlChannelManager().beginActiveTransfer();
  try {
    const pairing = await downloadPairing(draft.deviceId);
    await verifyDownloadOffer(pairing, draft.offer);
    if (control.cancelled) {
      return;
    }
    const file = await fileIo.open(partPath(context), fileIo.OpenMode.READ_WRITE | fileIo.OpenMode.CREATE);
    try {
      const info = await fileIo.stat(file.fd);
      if (info.size < draft.offset) {
        await recordDownload(context, draft, 0, false);
      }
      if (info.size !== draft.offset) {
        await fileIo.truncate(file.fd, draft.offset);
        await fileIo.fsync(file.fd);
      }
      progress(draft.offset);
      while (draft.offset < draft.offer.size && !control.cancelled) {
        const block = await downloadBlock(pairing, draft.offer, draft.offset);
        if (control.cancelled) {
          return;
        }
        fileIo.lseek(file.fd, draft.offset, fileIo.WhenceType.SEEK_SET);
        const written = await fileIo.write(file.fd, block);
        if (written !== block.byteLength) {
          throw new Error('写入未完成，请检查手机剩余空间后继续。');
        }
        await fileIo.fsync(file.fd);
        await recordDownload(context, draft, draft.offset + written, false);
        progress(draft.offset);
      }
      if (!control.cancelled) {
        await verifyDownloadedFile(file, draft.offer);
        if (!control.cancelled) {
          await recordDownload(context, draft, draft.offset, true);
        }
      }
    } finally {
      await fileIo.close(file);
    }
  } finally {
    controlChannelManager().endActiveTransfer();
  }
}

export async function saveDownloadedFile(context: common.Context, draft: DownloadDraft, uri: string): Promise<void> {
  const source = await fileIo.open(partPath(context), fileIo.OpenMode.READ_ONLY);
  try {
    await verifyDownloadedFile(source, draft.offer);
    fileIo.lseek(source.fd, 0, fileIo.WhenceType.SEEK_SET);
    const target = await fileIo.open(uri, fileIo.OpenMode.WRITE_ONLY | fileIo.OpenMode.TRUNC);
    try {
      await fileIo.copyFile(source.fd, target.fd);
      if ((await fileIo.stat(target.fd)).size !== draft.offer.size) {
        throw new Error('保存后的文件长度不正确。');
      }
      await fileIo.fsync(target.fd);
    } finally {
      await fileIo.close(target);
    }
  } finally {
    await fileIo.close(source);
  }
}

export async function clearDownload(context: common.Context): Promise<void> {
  try {
    await fileIo.unlink(partPath(context));
  } catch (error) {
    if ((error as BusinessError).code !== 13900002) {
      throw new Error('无法清理下载的临时文件。');
    }
  }
  await saveDownloadDraft(context, undefined);
}
