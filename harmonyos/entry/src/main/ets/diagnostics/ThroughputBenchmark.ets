import { http } from '@kit.NetworkKit';
import { StoredPairing } from '../pairing/PairingAsset';
import { PairedResponse, pairedTransferRequest } from '../pairing/PairingConnection';

/**
 * 已配对链路的零磁盘 I/O 内存吞吐基线测速。
 * 上行复用同一块预分配缓冲 POST 到吞吐接收端点，
 * 下行按块从吞吐源端点拉取，全程不落盘，走已配对会话池连接复用。
 */

export interface ThroughputResult {
  uplinkMbps: number;
  downlinkMbps: number;
  totalBytesEachWay: number;
  uplinkMs: number;
  downlinkMs: number;
  summary: string;
}

const DEFAULT_BLOCK_BYTES: number = 4 * 1024 * 1024;
const DEFAULT_BLOCKS: number = 4;
const TRANSFER_TIMEOUT_MS: number = 60000;
const BYTES_PER_MB: number = 1024 * 1024;
const HTTP_OK_MIN: number = 200;
const HTTP_OK_MAX: number = 299;

function megaBytesPerSecond(totalBytes: number, elapsedMs: number): number {
  const safeElapsedMs = elapsedMs > 0 ? elapsedMs : 1;
  return Math.round((totalBytes / BYTES_PER_MB) / (safeElapsedMs / 1000) * 100) / 100;
}

export async function runLinkThroughputBenchmark(pairing: StoredPairing,
  blockSizeBytes: number = DEFAULT_BLOCK_BYTES, blocks: number = DEFAULT_BLOCKS): Promise<ThroughputResult> {
  if (blockSizeBytes <= 0 || blocks <= 0) {
    throw new Error('测速参数不合法：块大小与块数必须为正数。');
  }
  // 预分配单块非零填充缓冲，整个测速过程零磁盘 I/O，上行全部复用同一块内存。
  const blockBuffer = new ArrayBuffer(blockSizeBytes);
  const blockBytes = new Uint8Array(blockBuffer);
  for (let i = 0; i < blockBytes.length; i++) {
    blockBytes[i] = (i * 31 + 7) & 0xFF;
  }
  const totalBytesEachWay = blockSizeBytes * blocks;

  // 上行：同一缓冲复用发送 blocks 次到吞吐接收端点，统计总耗时。
  const uplinkStartMs = Date.now();
  for (let i = 0; i < blocks; i++) {
    const response: PairedResponse = await pairedTransferRequest(pairing, http.RequestMethod.POST,
      '/v1/diagnostics/throughput-sink', blockBuffer, TRANSFER_TIMEOUT_MS, 0);
    if (response.responseCode < HTTP_OK_MIN || response.responseCode > HTTP_OK_MAX) {
      throw new Error(`上行测速第 ${i + 1} 块返回 HTTP ${response.responseCode}。`);
    }
  }
  const uplinkMs = Date.now() - uplinkStartMs;

  // 下行：按块请求吞吐源端点，统计总耗时。
  const downlinkStartMs = Date.now();
  for (let i = 0; i < blocks; i++) {
    const response: PairedResponse = await pairedTransferRequest(pairing, http.RequestMethod.GET,
      `/v1/diagnostics/throughput-source?bytes=${blockSizeBytes}`, undefined, TRANSFER_TIMEOUT_MS,
      blockSizeBytes);
    if (response.responseCode !== http.ResponseCode.OK) {
      throw new Error(`下行测速第 ${i + 1} 块返回 HTTP ${response.responseCode}。`);
    }
    if (!(response.result instanceof ArrayBuffer) || response.result.byteLength !== blockSizeBytes) {
      throw new Error(`下行测速第 ${i + 1} 块返回的数据长度不正确。`);
    }
  }
  const downlinkMs = Date.now() - downlinkStartMs;

  const uplinkMbps = megaBytesPerSecond(totalBytesEachWay, uplinkMs);
  const downlinkMbps = megaBytesPerSecond(totalBytesEachWay, downlinkMs);
  const summary = `已配对链路内存吞吐基线：上行 ${uplinkMbps} MB/s（${totalBytesEachWay} 字节 / ${uplinkMs} ms），` +
    `下行 ${downlinkMbps} MB/s（${totalBytesEachWay} 字节 / ${downlinkMs} ms）。`;
  return {
    uplinkMbps: uplinkMbps,
    downlinkMbps: downlinkMbps,
    totalBytesEachWay: totalBytesEachWay,
    uplinkMs: uplinkMs,
    downlinkMs: downlinkMs,
    summary: summary
  };
}
