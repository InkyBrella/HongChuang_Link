import { util } from '@kit.ArkTS';
import { fileIo, fileShare, fileUri } from '@kit.CoreFileKit';
import { cryptoFramework } from '@kit.CryptoArchitectureKit';

export const uploadChunkSize = 1024 * 1024;
export const maxUploadSize = 8 * 1024 * 1024 * 1024;

export interface UploadMetadata {
  requestId: string;
  fileName: string;
  size: number;
  sha256: string;
}

export interface UploadDraft {
  uri: string;
  modifiedAt: number;
  deviceId: string;
  metadata: UploadMetadata;
  uploadId: string;
  createAttempted: boolean;
  sampleSha256?: string;
}

export async function tryPersistReadPermission(uri: string): Promise<void> {
  if (canIUse('SystemCapability.FileManagement.AppFileService.FolderAuthorization')) {
    try {
      const policies: Array<fileShare.PolicyInfo> = [
        { uri: uri, operationMode: fileShare.OperationMode.READ_MODE }
      ];
      await fileShare.persistPermission(policies);
    } catch (_) {
    }
  }
}

export async function tryActivateReadPermission(uri: string): Promise<void> {
  if (canIUse('SystemCapability.FileManagement.AppFileService.FolderAuthorization')) {
    try {
      const policies: Array<fileShare.PolicyInfo> = [
        { uri: uri, operationMode: fileShare.OperationMode.READ_MODE }
      ];
      await fileShare.activatePermission(policies);
    } catch (_) {
    }
  }
}

export function isUploadIdentifier(value: string): boolean {
  return typeof value === 'string' && value.length === 22 && /^[A-Za-z0-9_-]{21}[AQgw]$/.test(value);
}

export function validTransferChunkSize(size: number): boolean {
  return size === uploadChunkSize || size === 2 * uploadChunkSize || size === 4 * uploadChunkSize;
}

export async function readUploadChunk(fd: number, offset: number, length: number): Promise<ArrayBuffer> {
  fileIo.lseek(fd, offset, fileIo.WhenceType.SEEK_SET);
  const data = new ArrayBuffer(length);
  let read = await fileIo.read(fd, data);
  while (read < length) {
    const remaining = new ArrayBuffer(length - read);
    const count = await fileIo.read(fd, remaining);
    if (count <= 0) {
      throw new Error('文件读取中断，请重新选择文件。');
    }
    new Uint8Array(data).set(new Uint8Array(remaining, 0, count), read);
    read += count;
  }
  return data;
}

export async function prepareUpload(uri: string, deviceId: string): Promise<UploadDraft> {
  await tryPersistReadPermission(uri);
  const name = new fileUri.FileUri(uri).name;
  const file = await fileIo.open(uri, fileIo.OpenMode.READ_ONLY);
  try {
    const stat = await fileIo.stat(file.fd);
    if (!stat.isFile() || !Number.isSafeInteger(stat.size) || stat.size < 0 || stat.size > maxUploadSize) {
      throw new Error('请选择不超过 8 GiB 的文件。');
    }
    const sha256 = await sha256File(file.fd, stat.size);
    const sampleSha256 = await computeEdgeSampleSha256(file.fd, stat.size);
    const after = await fileIo.stat(file.fd);
    if (stat.size !== after.size || stat.mtime !== after.mtime) {
      throw new Error('所选文件已变化，请重新选择。');
    }
    const random = (await cryptoFramework.createRandom().generateRandom(16)).data;
    const requestId = new util.Base64Helper().encodeToStringSync(random, util.Type.BASIC_URL_SAFE).replace(/=+$/, '');
    const metadata: UploadMetadata = { requestId, fileName: name, size: stat.size, sha256 };
    return {
      uri, modifiedAt: stat.mtime, deviceId, metadata, uploadId: '', createAttempted: false, sampleSha256
    };
  } finally {
    await fileIo.close(file);
  }
}

export async function resumeUploadFromReselectedFile(uri: string, original: UploadDraft): Promise<UploadDraft> {
  await tryPersistReadPermission(uri);
  const name = new fileUri.FileUri(uri).name;
  const file = await fileIo.open(uri, fileIo.OpenMode.READ_ONLY);
  try {
    const stat = await fileIo.stat(file.fd);
    if (!stat.isFile() || !Number.isSafeInteger(stat.size) || stat.size < 0) {
      throw new Error('无法读取所选文件。');
    }
    if (stat.size !== original.metadata.size) {
      throw new Error('所选文件的长度与原文件不同。');
    }
    const sample = original.sampleSha256;
    if (name === original.metadata.fileName && stat.mtime === original.modifiedAt &&
      sample !== undefined && sample.length === 64) {
      const edge = await computeEdgeSampleSha256(file.fd, stat.size);
      if (edge === sample) {
        return {
          uri: uri, modifiedAt: stat.mtime, deviceId: original.deviceId, metadata: original.metadata,
          uploadId: original.uploadId, createAttempted: original.createAttempted, sampleSha256: edge
        };
      }
    }
    const sha256 = await sha256File(file.fd, stat.size);
    if (sha256 !== original.metadata.sha256) {
      throw new Error('所选文件的 SHA-256 或长度与原文件不同。');
    }
    return {
      uri: uri, modifiedAt: stat.mtime, deviceId: original.deviceId, metadata: original.metadata,
      uploadId: original.uploadId, createAttempted: original.createAttempted, sampleSha256: original.sampleSha256
    };
  } finally {
    await fileIo.close(file);
  }
}

const edgeSampleSize = 65536;

async function computeEdgeSampleSha256(fd: number, size: number): Promise<string> {
  const digest = cryptoFramework.createMd('SHA256');
  const head = await readUploadChunk(fd, 0, Math.min(edgeSampleSize, size));
  await digest.update({ data: new Uint8Array(head) });
  if (size > edgeSampleSize) {
    const tail = Math.min(edgeSampleSize, size - edgeSampleSize);
    const last = await readUploadChunk(fd, size - tail, tail);
    await digest.update({ data: new Uint8Array(last) });
  }
  const digestBytes = (await digest.digest()).data;
  let sha256 = '';
  for (const byte of digestBytes) {
    sha256 += byte.toString(16).padStart(2, '0');
  }
  return sha256;
}

export async function sha256File(fd: number, size: number): Promise<string> {
  const digest = cryptoFramework.createMd('SHA256');
  for (let offset = 0; offset < size; offset += uploadChunkSize) {
    const chunk = await readUploadChunk(fd, offset, Math.min(uploadChunkSize, size - offset));
    await digest.update({ data: new Uint8Array(chunk) });
  }
  const digestBytes = (await digest.digest()).data;
  let sha256 = '';
  for (const byte of digestBytes) {
    sha256 += byte.toString(16).padStart(2, '0');
  }
  return sha256;
}
