/**
 * @file 上传文件读取与指纹计算模块。
 * 负责持久化所选文件的只读权限（应用重启后仍可继续读取以续传）、
 * 计算整文件 SHA-256 及首尾各 64 KiB 边缘采样摘要（断点续传重选原文件时快速核验），
 * 并提供按偏移的分块读取，供分块上传流程使用。
 */
import { util } from '@kit.ArkTS';
import { fileIo, fileShare, fileUri } from '@kit.CoreFileKit';
import { cryptoFramework } from '@kit.CryptoArchitectureKit';
import { hilog } from '@kit.PerformanceAnalysisKit';

/** 分块大小基准 1 MiB；远端可协商 2/4 MiB 档位。 */
export const uploadChunkSize = 1024 * 1024;
/** 单文件上传上限 8 GiB。 */
export const maxUploadSize = 8 * 1024 * 1024 * 1024;

/** 上传任务元数据：请求 ID、文件名、大小与整文件 SHA-256。 */
export interface UploadMetadata {
  requestId: string;
  fileName: string;
  size: number;
  sha256: string;
}

/** 上传草稿：记录文件 URI、修改时间与任务元数据，支撑断点续传与本地持久化。 */
export interface UploadDraft {
  uri: string;
  modifiedAt: number;
  deviceId: string;
  metadata: UploadMetadata;
  uploadId: string;
  createAttempted: boolean;
  sampleSha256?: string;
}

/** 持久化目标 URI 的只读权限，确保跨会话后仍可读取原文件继续上传。 */
export async function tryPersistReadPermission(uri: string): Promise<void> {
  if (canIUse('SystemCapability.FileManagement.AppFileService.FolderAuthorization')) {
    try {
      const policies: Array<fileShare.PolicyInfo> = [
        { uri: uri, operationMode: fileShare.OperationMode.READ_MODE }
      ];
      await fileShare.persistPermission(policies);
    } catch (error) {
      hilog.warn(0x0227, 'HclUpload', 'persistPermission failed: %{public}s', String(error));
    }
  }
}

/** 激活已持久化的只读权限（每次重新打开文件前调用）。 */
export async function tryActivateReadPermission(uri: string): Promise<void> {
  if (canIUse('SystemCapability.FileManagement.AppFileService.FolderAuthorization')) {
    try {
      const policies: Array<fileShare.PolicyInfo> = [
        { uri: uri, operationMode: fileShare.OperationMode.READ_MODE }
      ];
      await fileShare.activatePermission(policies);
    } catch (error) {
      hilog.warn(0x0227, 'HclUpload', 'activatePermission failed: %{public}s', String(error));
    }
  }
}

/** 校验上传任务 ID 格式：22 位 URL 安全 Base64。 */
export function isUploadIdentifier(value: string): boolean {
  return typeof value === 'string' && value.length === 22 && /^[A-Za-z0-9_-]{21}[AQgw]$/.test(value);
}

/** 校验分块大小是否为约定的 1/2/4 MiB 档位。 */
export function validTransferChunkSize(size: number): boolean {
  return size === uploadChunkSize || size === 2 * uploadChunkSize || size === 4 * uploadChunkSize;
}

/** 从文件指定偏移读取固定长度数据，循环补齐直至读满请求长度。 */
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

/**
 * 新任务预处理：持久化只读权限、校验文件大小上限、计算整文件与边缘采样 SHA-256，
 * 确认文件在计算期间未被修改后生成上传草稿。
 */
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

/**
 * 断点续传重选原文件：优先以首尾各 64 KiB 边缘采样摘要快速核验同一文件，
 * 不匹配时回退整文件 SHA-256 比对，核验通过后沿用原任务元数据与断点。
 */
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

/** 计算首尾各 64 KiB 边缘采样的 SHA-256，用于快速识别同一文件。 */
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

/** 计算单个分块的 SHA-256 十六进制摘要，作为 X-Chunk-Sha256 校验值。 */
export async function sha256ChunkHex(chunk: ArrayBuffer): Promise<string> {
  const md = cryptoFramework.createMd('SHA256');
  const input: cryptoFramework.DataBlob = { data: new Uint8Array(chunk) };
  await md.update(input);
  const digestBytes = (await md.digest()).data;
  let hex = '';
  for (let i = 0; i < digestBytes.length; i++) {
    hex += digestBytes[i].toString(16).padStart(2, '0');
  }
  return hex;
}

/** 按 1 MiB 分块流式计算整文件 SHA-256。 */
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
