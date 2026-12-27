/**
 * @file 反向分享下载连接模块。
 * 封装向 Windows 端查询反向分享元数据与分块流式拉取文件数据的
 * HTTPS 请求，包含分享字段合法性校验、分享失效与凭证失效的
 * 错误映射，以及按偏移量分块拉取下载流。
 */
import { http } from '@kit.NetworkKit';
import { loadStoredPairing, loadStoredPairingByDevice, StoredPairing } from '../pairing/PairingAsset';
import { PairedResponse, pairedTransferRequest } from '../pairing/PairingConnection';
import { isUploadIdentifier, maxUploadSize, validTransferChunkSize } from '../upload/UploadFile';

const offersPath = '/v1/offers';

export interface DownloadOffer {
  offerId: string;
  fileName: string;
  size: number;
  sha256: string;
  chunkSize: number;
  chunkSha256?: string[];
  queueIndex?: number;
  queueTotal?: number;
}

interface OfferList {
  offers: DownloadOffer[];
}

export class OfferChangedError extends Error {
  constructor() {
    super('Windows 上的分享已失效或更换，请重新查找分享。');
  }
}

/**
 * 校验分享元数据的标识、文件名、大小、哈希与分块参数合法性。
 */
export function validDownloadOffer(offer: DownloadOffer | null): boolean {
  if (offer === null || !isUploadIdentifier(offer.offerId) || typeof offer.fileName !== 'string' ||
    !(offer.fileName.length > 0 && offer.fileName.length <= 1020) || offer.fileName === '.' || offer.fileName === '..' ||
    /[\/\\\u0000-\u001F]/.test(offer.fileName) || !Number.isSafeInteger(offer.size) ||
    !(offer.size >= 0 && offer.size <= maxUploadSize) || typeof offer.sha256 !== 'string' ||
    !/^[a-f0-9]{64}$/.test(offer.sha256) || !validTransferChunkSize(offer.chunkSize)) {
    return false;
  }
  if (offer.chunkSha256 !== undefined && offer.chunkSha256 !== null) {
    if (!Array.isArray(offer.chunkSha256)) {
      return false;
    }
    for (let i = 0; i < offer.chunkSha256.length; i++) {
      const item = offer.chunkSha256[i];
      if (typeof item !== 'string' || !/^[a-f0-9]{64}$/.test(item)) {
        return false;
      }
    }
  }
  if (offer.queueIndex !== undefined && offer.queueIndex !== null) {
    if (!Number.isSafeInteger(offer.queueIndex) || offer.queueIndex < 1) {
      return false;
    }
  }
  if (offer.queueTotal !== undefined && offer.queueTotal !== null) {
    if (!Number.isSafeInteger(offer.queueTotal) || offer.queueTotal < 1) {
      return false;
    }
  }
  return true;
}

/**
 * 加载与设备匹配的配对信息，配对已变化时抛出错误。
 */
export async function downloadPairing(deviceId: string): Promise<StoredPairing> {
  let pairing = await loadStoredPairingByDevice(deviceId);
  if (pairing === undefined) {
    pairing = await loadStoredPairing();
  }
  if (pairing === undefined || pairing.deviceId !== deviceId) {
    throw new Error('配对已变化，请从当前设备重新查找分享。');
  }
  return pairing;
}

function checkDownloadResponse(response: PairedResponse): void {
  if (response.responseCode === http.ResponseCode.OK) {
    return;
  }
  if (response.responseCode === 404 || response.responseCode === 410) {
    throw new OfferChangedError();
  }
  if (response.responseCode === 401) {
    throw new Error('设备凭证已失效，请重新配对。');
  }
  throw new Error(`Windows 返回 HTTP ${response.responseCode}。`);
}

/**
 * 查询 Windows 端当前生效的唯一反向分享元数据。
 */
export async function findDownloadOffer(deviceId: string): Promise<DownloadOffer | undefined> {
  const pairing = await downloadPairing(deviceId);
  const response = await pairedTransferRequest(pairing, http.RequestMethod.GET, offersPath);
  if (response.responseCode === 404) {
    return undefined;
  }
  checkDownloadResponse(response);
  if (typeof response.result === 'string') {
    const list = JSON.parse(response.result) as OfferList | null;
    if (list !== null && Array.isArray(list.offers)) {
      if (list.offers.length === 0) {
        return undefined;
      }
      if (list.offers.length === 1 && validDownloadOffer(list.offers[0])) {
        return list.offers[0];
      }
    }
  }
  throw new Error('Windows 返回了无效的分享列表。');
}

/**
 * 向 Windows 端复核分享未变更，并补充分块哈希列表。
 */
export async function verifyDownloadOffer(pairing: StoredPairing, offer: DownloadOffer): Promise<void> {
  const response = await pairedTransferRequest(pairing, http.RequestMethod.GET, `${offersPath}/${offer.offerId}`);
  checkDownloadResponse(response);
  if (typeof response.result === 'string') {
    const current = JSON.parse(response.result) as DownloadOffer | null;
    if (current !== null && validDownloadOffer(current) && current.offerId === offer.offerId &&
      current.size === offer.size && current.sha256 === offer.sha256 && current.chunkSize === offer.chunkSize) {
      if (current.chunkSha256 !== undefined && Array.isArray(current.chunkSha256)) {
        offer.chunkSha256 = current.chunkSha256;
      }
      return;
    }
  }
  throw new OfferChangedError();
}

/**
 * 按偏移量拉取一块下载数据，并校验返回长度与期望一致。
 */
export async function downloadBlock(pairing: StoredPairing, offer: DownloadOffer, offset: number): Promise<ArrayBuffer> {
  const response = await pairedTransferRequest(pairing, http.RequestMethod.GET,
    `${offersPath}/${offer.offerId}/chunks/${offset}`, undefined, 15000, offer.chunkSize);
  checkDownloadResponse(response);
  if (!(response.result instanceof ArrayBuffer) || response.result.byteLength !== Math.min(offer.chunkSize, offer.size - offset)) {
    throw new Error('Windows 返回的下载数据长度不正确。');
  }
  return response.result;
}
