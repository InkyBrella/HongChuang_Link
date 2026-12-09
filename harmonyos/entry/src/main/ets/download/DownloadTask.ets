import { common } from '@kit.AbilityKit';
import { preferences } from '@kit.ArkData';
import { BusinessError } from '@kit.BasicServicesKit';
import { fileIo, fileUri, picker } from '@kit.CoreFileKit';
import { cryptoFramework } from '@kit.CryptoArchitectureKit';
import { controlChannelManager } from '../discovery/ControlChannelManager';
import { isUploadIdentifier, sha256File } from '../upload/UploadFile';
import { downloadBlock, DownloadOffer, downloadPairing, validDownloadOffer, verifyDownloadOffer } from './DownloadConnection';

const preferenceName = 'lan-file-transfer-download';
const draftKey = 'active-download-v1';
const streamSliceSize = 1024 * 1024;
const flushChunkInterval = 4;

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
}

export async function loadDownloadDraft(context: common.Context, deviceId: string): Promise<DownloadDraft | undefined> {
  const storage = await preferences.getPreferences(context, { name: preferenceName });
  const saved = await storage.get(draftKey, '');
  if (saved === '') {
    return undefined;
  }
  if (typeof saved !== 'string' || saved.length > 524288) {
    throw new Error('Invalid download draft preference');
  }
  const draft = JSON.parse(saved) as DownloadDraft | null;
  if (draft === null || !isUploadIdentifier(draft.deviceId) || !draft.offer || !validDownloadOffer(draft.offer) ||
    typeof draft.verified !== 'boolean' || !Number.isSafeInteger(draft.offset) || draft.offset < 0 ||
    draft.offset > draft.offer.size || (draft.offset !== draft.offer.size && (draft.verified || draft.offset % draft.offer.chunkSize !== 0))) {
    throw new Error('Invalid download draft preference');
  }
  if (draft.targetDirPath !== undefined && typeof draft.targetDirPath !== 'string') {
    throw new Error('Invalid download draft preference');
  }
  if (draft.partFilePath !== undefined && typeof draft.partFilePath !== 'string') {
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
  if (draft.targetDirPath !== undefined && draft.targetDirPath.length > 0) {
    return `${draft.targetDirPath}/.${draft.offer.fileName}.${draft.offer.offerId.substring(0, 8)}.part`;
  }
  return `${context.filesDir}/download.part`;
}

function chooseUniqueFinalPath(dirPath: string, fileName: string): string {
  const direct = `${dirPath}/${fileName}`;
  if (!fileIo.accessSync(direct)) {
    return direct;
  }
  let stem = fileName;
  let extension = '';
  const dotIndex = fileName.lastIndexOf('.');
  if (dotIndex > 0 && dotIndex < fileName.length - 1) {
    stem = fileName.substring(0, dotIndex);
    extension = fileName.substring(dotIndex);
  }
  let candidate = direct;
  for (let i = 1; i <= 999; i++) {
    candidate = `${dirPath}/${stem} (${i})${extension}`;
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

async function feedWholeDigest(md: cryptoFramework.Md, file: fileIo.File, endOffset: number): Promise<void> {
  let fed = 0;
  while (fed < endOffset) {
    const sliceLength = Math.min(streamSliceSize, endOffset - fed);
    const slice = new ArrayBuffer(sliceLength);
    fileIo.lseek(file.fd, fed, fileIo.WhenceType.SEEK_SET);
    let read = await fileIo.read(file.fd, slice);
    while (read < sliceLength) {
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

export async function receiveDownload(context: common.Context, draft: DownloadDraft, control: DownloadControl,
  progress: (offset: number) => void): Promise<string | undefined> {
  controlChannelManager().beginActiveTransfer();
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
      const info = await fileIo.stat(file.fd);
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
        await feedWholeDigest(wholeMd, file, draft.offset);
      }
      let chunksSinceFlush = 0;
      while (draft.offset < draft.offer.size && !control.cancelled) {
        const block = await downloadBlock(pairing, draft.offer, draft.offset);
        if (control.cancelled) {
          return undefined;
        }
        const chunkIndex = Math.floor(draft.offset / draft.offer.chunkSize);
        if (draft.offer.chunkSha256 !== undefined && chunkIndex < draft.offer.chunkSha256.length) {
          const blockHash = await sha256HexOfBuffer(block);
          if (blockHash !== draft.offer.chunkSha256[chunkIndex]) {
            throw new Error('下载分块 SHA-256 校验失败，请重试继续下载。');
          }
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
          await saveDownloadDraft(context, undefined);
          draft.offset = 0;
          draft.verified = false;
          throw new Error('下载文件的长度或 SHA-256 校验失败，请取消后重新下载。');
        }
        await fileIo.fsync(file.fd);
        await fileIo.close(file);
        closed = true;
        if (draft.targetDirPath !== undefined && draft.targetDirPath.length > 0) {
          const finalPath = chooseUniqueFinalPath(draft.targetDirPath, draft.offer.fileName);
          await fileIo.rename(partFilePath, finalPath);
          await saveDownloadDraft(context, undefined);
          return basenameOf(finalPath);
        }
        await recordDownload(context, draft, draft.offset, true);
      }
      return undefined;
    } finally {
      if (!closed) {
        await fileIo.close(file);
      }
    }
  } finally {
    controlChannelManager().endActiveTransfer();
  }
}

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

export async function clearDownload(context: common.Context, draft?: DownloadDraft): Promise<void> {
  const paths: string[] = [];
  if (draft !== undefined) {
    const resolved = resolvePartPath(context, draft);
    if (resolved.length > 0) {
      paths.push(resolved);
    }
  }
  const sandboxPath = `${context.filesDir}/download.part`;
  if (paths.length === 0 || paths[0] !== sandboxPath) {
    paths.push(sandboxPath);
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
  await saveDownloadDraft(context, undefined);
}
