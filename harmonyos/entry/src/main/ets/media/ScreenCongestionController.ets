/**
 * 投屏媒体发送窗口与 0-3 级带回滞拥塞控制器。
 *
 * 32 字节大端 HL 媒体帧头布局（跨端统一规范）：
 *   [0..1]   魔数 'H','L'（0x48, 0x4C）
 *   [2]      版本号 version（uint8，当前必须为 1）
 *   [3]      标志位 flags（uint8：关键帧 / 编码配置 / 可丢弃 / 隐私遮罩）
 *   [4..7]   帧序号 seq（uint32 大端）
 *   [8..15]  采集时间戳 captureTsUs（int64 大端，微秒）
 *   [16..23] 编码完成时间戳 encodeDoneTsUs（int64 大端，微秒）
 *   [24..25] 视频宽度 width（uint16 大端）
 *   [26..27] 视频高度 height（uint16 大端）
 *   [28..29] 旋转角度 rotation（uint16 大端）
 *   [30]     时域层号 temporalLayer（uint8）
 *   [31]     降级等级 degradationLevel（uint8）：编码侧回显 + 实时降级等级写回位，
 *            发送前更新，供电脑端 HUD 直接展示
 */

export const MEDIA_HEADER_BYTES: number = 32;
export const FLAG_KEY_FRAME: number = 0x01;
export const FLAG_CODEC_CONFIG: number = 0x02;
export const FLAG_DROPPABLE: number = 0x04;
export const FLAG_PRIVACY_MASK: number = 0x08;

/** 待发队列硬上限：超窗积压必须严格截留在应用层，绝不塞进底层 Socket 缓冲。 */
const PENDING_QUEUE_HARD_LIMIT: number = 8;
/** 关闭在途窗口的对照模式下，仅保留一个宽松的安全上限防止内存无限增长。 */
const PENDING_QUEUE_SAFETY_LIMIT: number = 32;

/** 等级 0 基线编码参数。 */
const BASE_MAX_FPS: number = 30;
const BASE_QP_MIN: number = 22;
/** 各级降级参数。 */
const LEVEL1_QP_MIN: number = 24;
const LEVEL2_QP_MIN: number = 34;
const LEVEL3_QP_MIN: number = 36;
const LEVEL3_MAX_FPS: number = 15;
const TSVC_MAX_FPS: number = 30;
const NON_TSVC_MAX_FPS: number = 15;
const LEVEL2_BITRATE_FACTOR: number = 0.6;
const LEVEL3_BITRATE_FACTOR: number = 0.5;
/** 恢复观察窗基线与指数退避上限（抑制中档带宽下 L1<->L2 高频震荡）。 */
const BASE_RECOVERY_HOLD_MS: number = 1500;
const MAX_RECOVERY_HOLD_MS: number = 12000;
const OSCILLATION_WINDOW_MS: number = 8000;
const STABLE_RESET_MS: number = 10000;
const RTT_CALM_WINDOW_MS: number = 20000;

interface RttSample {
  tsMs: number;
  rttMs: number;
}

export interface ParsedMediaHeader {
  valid: boolean;
  flags: number;
  seq: number;
  width: number;
  height: number;
  rotation: number;
  temporalLayer: number;
  degradationLevel: number;
}

export interface ScreenAckPayload {
  type?: string;
  seq?: number;
  recvTsUs?: number;
  decodeUs?: number;
  convertUs?: number;
  droppedRender?: boolean;
}

export interface DegradationAction {
  changed: boolean;
  level: number;
  maxFps: number;
  qpMin: number;
  targetBitrate: number;
  requestKeyFrame: boolean;
}

export interface CongestionSnapshot {
  level: number;
  inFlightFrames: number;
  pendingQueueFrames: number;
  oldestUnackedAgeMs: number;
  droppedFrames: number;
  keyFrameRequests: number;
  lastAckSeq: number;
  lastDecodeUs: number;
  ackWindowEnabled: boolean;
}

export function parseMediaHeader(frame: ArrayBuffer): ParsedMediaHeader {
  if (frame.byteLength < MEDIA_HEADER_BYTES) {
    return {
      valid: false,
      flags: 0,
      seq: 0,
      width: 0,
      height: 0,
      rotation: 0,
      temporalLayer: 0,
      degradationLevel: 0
    };
  }
  const view = new DataView(frame);
  if (view.getUint8(0) !== 0x48 || view.getUint8(1) !== 0x4C) {
    return {
      valid: false,
      flags: 0,
      seq: 0,
      width: 0,
      height: 0,
      rotation: 0,
      temporalLayer: 0,
      degradationLevel: 0
    };
  }
  const version = view.getUint8(2);
  if (version !== 1) {
    return {
      valid: false,
      flags: 0,
      seq: 0,
      width: 0,
      height: 0,
      rotation: 0,
      temporalLayer: 0,
      degradationLevel: 0
    };
  }
  return {
    valid: true,
    flags: view.getUint8(3),
    seq: view.getUint32(4, false),
    width: view.getUint16(24, false),
    height: view.getUint16(26, false),
    rotation: view.getUint16(28, false),
    temporalLayer: view.getUint8(30),
    degradationLevel: view.getUint8(31)
  };
}

export function writeDegradationLevelToFrame(frame: ArrayBuffer, level: number): void {
  if (frame.byteLength < MEDIA_HEADER_BYTES) {
    return;
  }
  new Uint8Array(frame)[31] = level & 0xFF;
}

export class ScreenCongestionController {
  readonly baseBitrate: number;
  readonly tsvcSupported: boolean;
  readonly maxInFlight: number;
  readonly ackWindowEnabled: boolean;
  /** 应用层有界待发队列（硬上限 8 帧），超窗积压在此截留。 */
  pendingQueue: ArrayBuffer[] = [];
  /** 在途已发帧时间表：seq -> 发送时刻（毫秒）。 */
  inFlightSentMs: Map<number, number> = new Map<number, number>();
  currentLevel: number = 0;
  level1EnteredAtMs: number = 0;
  lowInFlightSinceMs: number = 0;
  /** 等级 0 拥塞防抖计时起点（毫秒），0 表示当前无持续拥塞计时。 */
  congestionSinceMs: number = 0;
  /** 动态恢复观察时长（指数退避，防止中等带宽下高频 L1<->L2 震荡）。 */
  recoveryHoldMs: number = BASE_RECOVERY_HOLD_MS;
  lastStepDownAtMs: number = 0;
  lastEscalationAtMs: number = 0;
  level0SinceMs: number = 0;
  /** 非拥塞期的带时间戳 ACK RTT 滑动窗口，杜绝拥塞排队延迟反向毒化基线 RTT。 */
  recentCalmRttSamples: RttSample[] = [];
  minObservedRttMs: number = 0;
  awaitingKeyFrame: boolean = false;
  private awaitingKeyFrameSinceMs: number = 0;
  private lastKeyFrameRetryMs: number = 0;
  droppedFrames: number = 0;
  keyFrameRequests: number = 0;
  lastAckSeq: number = 0;
  lastDecodeUs: number = 0;

  constructor(baseBitrate: number = 4000000, tsvcSupported: boolean = true,
    maxInFlight: number = 4, ackWindowEnabled: boolean = true) {
    this.baseBitrate = baseBitrate;
    this.tsvcSupported = tsvcSupported;
    this.maxInFlight = maxInFlight;
    this.ackWindowEnabled = ackWindowEnabled;
  }

  enqueueEncodedFrame(frame: ArrayBuffer, nowMs: number): DegradationAction {
    const hdr = parseMediaHeader(frame);
    if (!hdr.valid) {
      this.droppedFrames++;
      return this.buildCurrentAction(false, false);
    }
    if (this.awaitingKeyFrame) {
      const isKeyFrame = (hdr.flags & FLAG_KEY_FRAME) !== 0;
      const isPurePrivacyMask = this.isPurePrivacyMaskFrame(frame, hdr);
      if (!isKeyFrame && !isPurePrivacyMask) {
        // 等待关键帧期间，非关键帧且非纯 32B 隐私遮罩信号帧一律丢弃，尽快排干积压。
        this.droppedFrames++;
        return this.buildCurrentAction(false, false);
      }
      if (isKeyFrame) {
        this.awaitingKeyFrame = false;
        this.awaitingKeyFrameSinceMs = 0;
        this.lastKeyFrameRetryMs = 0;
      }
    }
    if (!this.ackWindowEnabled) {
      // 对照实验：关闭在途控制模式，直接入队并维持等级 0。
      while (this.pendingQueue.length >= PENDING_QUEUE_SAFETY_LIMIT) {
        this.pendingQueue.shift();
        this.droppedFrames++;
      }
      this.pendingQueue.push(frame);
      this.currentLevel = 0;
      return this.buildCurrentAction(false, false);
    }
    if (this.currentLevel >= 1 && this.tsvcSupported && (hdr.flags & FLAG_DROPPABLE) !== 0
      && (this.inFlightSentMs.size >= 3 || this.pendingQueue.length >= 2)) {
      // 拥塞期间且在途与队列均已明显积压时，才在发送前直接无损丢弃可丢弃的增强层帧。
      this.droppedFrames++;
      return this.buildCurrentAction(false, false);
    }
    let droppedReferenceFrame: boolean = false;
    while (this.pendingQueue.length >= PENDING_QUEUE_HARD_LIMIT) {
      let droppableIndex: number = -1;
      for (let i = 0; i < this.pendingQueue.length; i++) {
        const queuedHdr = parseMediaHeader(this.pendingQueue[i]);
        if (queuedHdr.valid && (queuedHdr.flags & FLAG_DROPPABLE) !== 0) {
          droppableIndex = i;
          break;
        }
      }
      if (droppableIndex >= 0) {
        this.pendingQueue.splice(droppableIndex, 1);
        this.droppedFrames++;
        continue;
      }
      const dropped = this.pendingQueue.shift();
      if (dropped === undefined) {
        break;
      }
      this.droppedFrames++;
      const droppedHdr = parseMediaHeader(dropped);
      if (droppedHdr.valid && !this.isPurePrivacyMaskFrame(dropped, droppedHdr)) {
        droppedReferenceFrame = true;
      }
    }
    if (droppedReferenceFrame) {
      // 队列溢出被迫丢弃了参考帧（IDR 或 L0 P 帧，含带隐私标记的 L0 视频帧）：
      // 若当前新帧本身为关键帧则清理其前残留的失效预测帧后直接入队；
      // 否则保留纯 32B 隐私信号帧、清空失效预测帧、进入等待关键帧态并请求编码器立即输出新 IDR，避免解码端花屏。
      const incomingIsKey: boolean = (hdr.flags & FLAG_KEY_FRAME) !== 0;
      const incomingIsPurePrivacy: boolean = this.isPurePrivacyMaskFrame(frame, hdr);
      const retained: ArrayBuffer[] = [];
      for (let i = 0; i < this.pendingQueue.length; i++) {
        const queuedFrame: ArrayBuffer = this.pendingQueue[i];
        const queuedHdr = parseMediaHeader(queuedFrame);
        if (this.isPurePrivacyMaskFrame(queuedFrame, queuedHdr)) {
          retained.push(queuedFrame);
        } else {
          this.droppedFrames++;
        }
      }
      if (incomingIsKey) {
        retained.push(frame);
        this.pendingQueue = retained;
        this.awaitingKeyFrame = false;
        return this.evaluate(nowMs);
      }
      this.pendingQueue = retained;
      if (incomingIsPurePrivacy) {
        this.pendingQueue.push(frame);
      } else {
        this.droppedFrames++;
      }
      this.awaitingKeyFrame = true;
      const evalAction: DegradationAction = this.evaluate(nowMs);
      if (!evalAction.requestKeyFrame) {
        this.keyFrameRequests++;
      }
      return {
        changed: evalAction.changed,
        level: evalAction.level,
        maxFps: evalAction.maxFps,
        qpMin: evalAction.qpMin,
        targetBitrate: evalAction.targetBitrate,
        requestKeyFrame: true
      };
    }
    this.pendingQueue.push(frame);
    return this.evaluate(nowMs);
  }

  popSendableFrames(nowMs: number): ArrayBuffer[] {
    const sendable: ArrayBuffer[] = [];
    if (!this.ackWindowEnabled) {
      while (this.pendingQueue.length > 0) {
        const frame = this.pendingQueue.shift();
        if (frame === undefined) {
          break;
        }
        const hdr = parseMediaHeader(frame);
        if (!hdr.valid) {
          this.droppedFrames++;
          continue;
        }
        writeDegradationLevelToFrame(frame, this.currentLevel);
        this.inFlightSentMs.set(hdr.seq, nowMs);
        sendable.push(frame);
      }
      return sendable;
    }
    while (this.inFlightSentMs.size < this.maxInFlight && this.pendingQueue.length > 0) {
      const frame = this.pendingQueue.shift();
      if (frame === undefined) {
        break;
      }
      const hdr = parseMediaHeader(frame);
      if (!hdr.valid) {
        this.droppedFrames++;
        continue;
      }
      writeDegradationLevelToFrame(frame, this.currentLevel);
      this.inFlightSentMs.set(hdr.seq, nowMs);
      sendable.push(frame);
    }
    return sendable;
  }

  /** 发送失败时立刻回收该帧占用的在途槽位；若丢失的是参考帧（IDR / L0 P 帧），立即清空失效预测帧并请求新 IDR 防止花屏。 */
  onSendFailed(seq: number, wasReferenceFrame: boolean, nowMs: number): DegradationAction {
    if (seq > 0) {
      this.inFlightSentMs.delete(seq);
    }
    this.droppedFrames++;
    if (wasReferenceFrame) {
      const retained: ArrayBuffer[] = [];
      for (let i = 0; i < this.pendingQueue.length; i++) {
        const queuedFrame: ArrayBuffer = this.pendingQueue[i];
        const queuedHdr = parseMediaHeader(queuedFrame);
        if (this.isPurePrivacyMaskFrame(queuedFrame, queuedHdr)) {
          retained.push(queuedFrame);
        } else {
          this.droppedFrames++;
        }
      }
      this.pendingQueue = retained;
      this.awaitingKeyFrame = true;
      const evalAction: DegradationAction = this.evaluate(nowMs);
      if (!evalAction.requestKeyFrame) {
        this.keyFrameRequests++;
      }
      return {
        changed: evalAction.changed,
        level: evalAction.level,
        maxFps: evalAction.maxFps,
        qpMin: evalAction.qpMin,
        targetBitrate: evalAction.targetBitrate,
        requestKeyFrame: true
      };
    }
    return this.evaluate(nowMs);
  }

  onAckReceived(ack: ScreenAckPayload, nowMs: number): DegradationAction {
    const inFlightBeforeAck: number = this.inFlightSentMs.size;
    if (typeof ack.seq === 'number') {
      const ackSeq = ack.seq;
      const ackedSeqs: number[] = [];
      let matchedSentAtMs: number = 0;
      this.inFlightSentMs.forEach((sentAtMs: number, seq: number) => {
        if (seq <= ackSeq) {
          ackedSeqs.push(seq);
          if (seq === ackSeq) {
            matchedSentAtMs = sentAtMs;
          }
        }
      });
      for (let i = 0; i < ackedSeqs.length; i++) {
        this.inFlightSentMs.delete(ackedSeqs[i]);
      }
      if (matchedSentAtMs > 0 && nowMs >= matchedSentAtMs) {
        const rttMs: number = nowMs - matchedSentAtMs;
        const isCalmSample: boolean = this.currentLevel === 0 && inFlightBeforeAck <= 1;
        this.recordRttSample(rttMs, nowMs, isCalmSample);
      }
      this.lastAckSeq = ackSeq;
    }
    if (typeof ack.decodeUs === 'number') {
      this.lastDecodeUs = ack.decodeUs;
    }
    return this.evaluate(nowMs);
  }

  private recordRttSample(rttMs: number, nowMs: number, isCalmSample: boolean): void {
    const clamped: number = Math.min(180, Math.max(5, rttMs));
    // 严格更低的新 RTT 随时可立即压低基线；仅在非拥塞期才允许样本进入上行淘汰窗口，防止拥塞排队延迟毒化基线。
    if (!isCalmSample) {
      if (this.minObservedRttMs === 0 || clamped < this.minObservedRttMs) {
        this.minObservedRttMs = clamped;
        this.recentCalmRttSamples.push({ tsMs: nowMs, rttMs: clamped });
      }
      return;
    }
    this.recentCalmRttSamples.push({ tsMs: nowMs, rttMs: clamped });
    while (this.recentCalmRttSamples.length > 1 &&
      nowMs - this.recentCalmRttSamples[0].tsMs > RTT_CALM_WINDOW_MS) {
      this.recentCalmRttSamples.shift();
    }
    let minVal = this.recentCalmRttSamples[0].rttMs;
    for (let i = 1; i < this.recentCalmRttSamples.length; i++) {
      if (this.recentCalmRttSamples[i].rttMs < minVal) {
        minVal = this.recentCalmRttSamples[i].rttMs;
      }
    }
    this.minObservedRttMs = Math.min(180, minVal);
  }

  private noteEscalation(nowMs: number): void {
    this.level0SinceMs = 0;
    this.lastEscalationAtMs = nowMs;
    if (this.lastStepDownAtMs > 0 && nowMs - this.lastStepDownAtMs <= OSCILLATION_WINDOW_MS) {
      this.recoveryHoldMs = Math.min(MAX_RECOVERY_HOLD_MS, this.recoveryHoldMs * 2);
      // 每次刚恢复即反弹仅倍增一次，防止单次连续升级 L0->L1->L2->L3 连倍 3 次导致 36s 恢复迟钝。
      this.lastStepDownAtMs = 0;
    }
  }

  evaluate(nowMs: number): DegradationAction {
    if (!this.ackWindowEnabled) {
      return this.buildCurrentAction(false, false);
    }
    const entryLevel = this.currentLevel;
    const inFlight = this.inFlightSentMs.size;
    const oldestAgeMs = this.oldestUnackedAgeMs(nowMs);
    const baselineRttMs = this.minObservedRttMs > 0 ? this.minObservedRttMs : 30;
    const escalateAgeLimitMs = Math.max(120, baselineRttMs + 80);
    const recoverAgeLimitMs = Math.max(100, baselineRttMs + 45);
    const severeAgeLimitMs = Math.max(450, baselineRttMs + 350);
    const ackStallEvictMs = Math.max(4000, severeAgeLimitMs * 4);

    // 防止应用层 screen.ack 全部丢失而 WS ping/pong 仍存活导致在途 4 个名额永久占满死锁：
    // 对超过 ackStallEvictMs 的极老未确认帧做超时清理并请求新 IDR 恢复推流。
    let evictedStaleInFlight: boolean = false;
    const staleKeys: number[] = [];
    this.inFlightSentMs.forEach((sentAtMs: number, seq: number) => {
      if (nowMs - sentAtMs > ackStallEvictMs) {
        staleKeys.push(seq);
      }
    });
    if (staleKeys.length > 0) {
      for (let i = 0; i < staleKeys.length; i++) {
        this.inFlightSentMs.delete(staleKeys[i]);
      }
      evictedStaleInFlight = true;
      this.awaitingKeyFrame = true;
      this.awaitingKeyFrameSinceMs = nowMs;
      this.lastKeyFrameRetryMs = nowMs;
    }

    // 静止画面或丢帧后若长时间处于 awaitingKeyFrame，周期性重发关键帧请求以避免永久卡帧。
    let retryKeyFrame: boolean = evictedStaleInFlight;
    if (this.awaitingKeyFrame) {
      if (this.awaitingKeyFrameSinceMs === 0) {
        this.awaitingKeyFrameSinceMs = nowMs;
      } else if (nowMs - this.awaitingKeyFrameSinceMs >= 5000 && nowMs - this.lastKeyFrameRetryMs >= 2000) {
        this.lastKeyFrameRetryMs = nowMs;
        this.keyFrameRequests++;
        retryKeyFrame = true;
      }
    } else {
      this.awaitingKeyFrameSinceMs = 0;
      this.lastKeyFrameRetryMs = 0;
    }

    const updatedInFlight = this.inFlightSentMs.size;
    const updatedOldestAgeMs = evictedStaleInFlight ? this.oldestUnackedAgeMs(nowMs) : oldestAgeMs;
    // 重度（等级 3）：在途打满且队列严重积压，或仅在在途窗口确有积压且最老未确认帧超时。
    // 后者要求 inFlight >= 3，防止应用横竖屏切换主线程短暂繁忙未消费 ACK 时，
    // 在 inFlight = 1 下从 L0 一步误跳至 L3 压低帧率。
    if (evictedStaleInFlight || (updatedInFlight >= this.maxInFlight && this.pendingQueue.length >= 4)
      || (updatedInFlight >= 3 && updatedOldestAgeMs > severeAgeLimitMs)) {
      const keptPrivacyFrames: ArrayBuffer[] = [];
      for (let i = 0; i < this.pendingQueue.length; i++) {
        const queued = this.pendingQueue[i];
        const queuedHdr = parseMediaHeader(queued);
        if (this.isPurePrivacyMaskFrame(queued, queuedHdr)) {
          keptPrivacyFrames.push(queued);
        } else {
          this.droppedFrames++;
        }
      }
      this.pendingQueue = keptPrivacyFrames;
      this.awaitingKeyFrame = true;
      if (this.awaitingKeyFrameSinceMs === 0) {
        this.awaitingKeyFrameSinceMs = nowMs;
      }
      this.keyFrameRequests++;
      if (entryLevel < 3) {
        this.noteEscalation(nowMs);
      }
      this.currentLevel = 3;
      this.congestionSinceMs = 0;
      this.lowInFlightSinceMs = 0;
      return {
        changed: entryLevel !== 3,
        level: 3,
        maxFps: LEVEL3_MAX_FPS,
        qpMin: LEVEL3_QP_MIN,
        targetBitrate: Math.floor(this.baseBitrate * LEVEL3_BITRATE_FACTOR),
        requestKeyFrame: true
      };
    }
    if (retryKeyFrame) {
      return this.buildCurrentAction(false, true);
    }

    if (this.currentLevel === 0) {
      if (this.level0SinceMs === 0) {
        this.level0SinceMs = nowMs;
      } else if (this.recoveryHoldMs > BASE_RECOVERY_HOLD_MS && nowMs - this.level0SinceMs >= STABLE_RESET_MS) {
        this.recoveryHoldMs = BASE_RECOVERY_HOLD_MS;
      }
      // 轻度（等级 1）进入判定：持续拥塞满 200ms 防抖，避免瞬时抖动误升级。
      if (inFlight >= this.maxInFlight || oldestAgeMs > escalateAgeLimitMs) {
        if (this.congestionSinceMs === 0) {
          this.congestionSinceMs = nowMs;
        }
        if (nowMs - this.congestionSinceMs >= 200) {
          this.noteEscalation(nowMs);
          this.currentLevel = 1;
          this.level1EnteredAtMs = nowMs;
          this.congestionSinceMs = 0;
          this.lowInFlightSinceMs = 0;
        }
      } else {
        this.congestionSinceMs = 0;
      }
    } else if (this.currentLevel === 1) {
      // 中度（等级 2）升级判定：连续保持拥塞满 600ms 才升级。
      if (inFlight >= 3 || oldestAgeMs > escalateAgeLimitMs) {
        if (this.level1EnteredAtMs === 0) {
          this.level1EnteredAtMs = nowMs;
        }
        if (nowMs - this.level1EnteredAtMs >= 600) {
          this.noteEscalation(nowMs);
          this.currentLevel = 2;
          this.lowInFlightSinceMs = 0;
        }
      } else if (inFlight <= 2 && oldestAgeMs <= recoverAgeLimitMs) {
        // 链路已恢复宽松，重置升级计时，避免历史偶发抖动累加误升 L2。
        this.level1EnteredAtMs = 0;
      }
    }

    // 带指数退避的自适应回滞恢复判定：
    // 1. 当在途 <= 1 且延迟未超自适应门限时即使在 90-110ms 高基线 RTT 无线环境下也可安全恢复，避免永久锁死 L2；
    // 2. 若降级恢复后 8 秒内再次触发拥塞，recoveryHoldMs 指数退避（1.5s -> 3s -> 6s -> 12s），抑制 L1<->L2 震荡。
    if (this.currentLevel > 0) {
      const linkCalm = (inFlight <= 1 && oldestAgeMs <= recoverAgeLimitMs + 30) ||
        (inFlight <= 2 && oldestAgeMs <= recoverAgeLimitMs);
      if (linkCalm) {
        if (this.lowInFlightSinceMs === 0) {
          this.lowInFlightSinceMs = nowMs;
        }
        if (nowMs - this.lowInFlightSinceMs >= this.recoveryHoldMs) {
          this.currentLevel = this.currentLevel - 1;
          this.lastStepDownAtMs = nowMs;
          if (this.lastEscalationAtMs > 0 && nowMs - this.lastEscalationAtMs >= STABLE_RESET_MS &&
            this.recoveryHoldMs > BASE_RECOVERY_HOLD_MS) {
            this.recoveryHoldMs = Math.max(BASE_RECOVERY_HOLD_MS, Math.floor(this.recoveryHoldMs / 2));
          }
          if (this.currentLevel > 0) {
            this.lowInFlightSinceMs = nowMs;
            if (this.currentLevel === 1) {
              this.level1EnteredAtMs = 0;
            }
          } else {
            this.lowInFlightSinceMs = 0;
            this.congestionSinceMs = 0;
            this.level0SinceMs = nowMs;
          }
        }
      } else {
        this.lowInFlightSinceMs = 0;
      }
    }

    return this.buildCurrentAction(this.currentLevel !== entryLevel, false);
  }

  getSnapshot(nowMs: number): CongestionSnapshot {
    return {
      level: this.currentLevel,
      inFlightFrames: this.inFlightSentMs.size,
      pendingQueueFrames: this.pendingQueue.length,
      oldestUnackedAgeMs: this.oldestUnackedAgeMs(nowMs),
      droppedFrames: this.droppedFrames,
      keyFrameRequests: this.keyFrameRequests,
      lastAckSeq: this.lastAckSeq,
      lastDecodeUs: this.lastDecodeUs,
      ackWindowEnabled: this.ackWindowEnabled
    };
  }

  reset(): void {
    this.pendingQueue = [];
    this.inFlightSentMs.clear();
    this.currentLevel = 0;
    this.level1EnteredAtMs = 0;
    this.lowInFlightSinceMs = 0;
    this.congestionSinceMs = 0;
    this.recoveryHoldMs = BASE_RECOVERY_HOLD_MS;
    this.lastStepDownAtMs = 0;
    this.lastEscalationAtMs = 0;
    this.level0SinceMs = 0;
    this.recentCalmRttSamples = [];
    this.minObservedRttMs = 0;
    this.awaitingKeyFrame = false;
    this.awaitingKeyFrameSinceMs = 0;
    this.lastKeyFrameRetryMs = 0;
    this.droppedFrames = 0;
    this.keyFrameRequests = 0;
    this.lastAckSeq = 0;
    this.lastDecodeUs = 0;
  }

  /** 判断是否为无视频载荷的纯 32 字节隐私遮罩信号帧（与携带隐私标记的编码视频帧区分）。 */
  private isPurePrivacyMaskFrame(frame: ArrayBuffer, hdr: ParsedMediaHeader): boolean {
    return hdr.valid && hdr.flags === FLAG_PRIVACY_MASK && frame.byteLength === MEDIA_HEADER_BYTES;
  }

  private buildCurrentAction(changed: boolean, requestKeyFrame: boolean): DegradationAction {
    if (this.currentLevel === 3) {
      return {
        changed: changed,
        level: 3,
        maxFps: LEVEL3_MAX_FPS,
        qpMin: LEVEL3_QP_MIN,
        targetBitrate: Math.floor(this.baseBitrate * LEVEL3_BITRATE_FACTOR),
        requestKeyFrame: requestKeyFrame
      };
    }
    if (this.currentLevel === 2) {
      return {
        changed: changed,
        level: 2,
        maxFps: this.tsvcSupported ? TSVC_MAX_FPS : NON_TSVC_MAX_FPS,
        qpMin: LEVEL2_QP_MIN,
        targetBitrate: Math.floor(this.baseBitrate * LEVEL2_BITRATE_FACTOR),
        requestKeyFrame: requestKeyFrame
      };
    }
    if (this.currentLevel === 1) {
      return {
        changed: changed,
        level: 1,
        maxFps: this.tsvcSupported ? TSVC_MAX_FPS : NON_TSVC_MAX_FPS,
        qpMin: LEVEL1_QP_MIN,
        targetBitrate: this.baseBitrate,
        requestKeyFrame: requestKeyFrame
      };
    }
    return {
      changed: changed,
      level: 0,
      maxFps: BASE_MAX_FPS,
      qpMin: BASE_QP_MIN,
      targetBitrate: this.baseBitrate,
      requestKeyFrame: requestKeyFrame
    };
  }

  private oldestUnackedAgeMs(nowMs: number): number {
    let oldestSentMs = 0;
    this.inFlightSentMs.forEach((sentAtMs: number) => {
      if (oldestSentMs === 0 || sentAtMs < oldestSentMs) {
        oldestSentMs = sentAtMs;
      }
    });
    if (oldestSentMs === 0) {
      return 0;
    }
    const ageMs = nowMs - oldestSentMs;
    return ageMs > 0 ? ageMs : 0;
  }
}
