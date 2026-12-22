/**
 * 无声投屏会话层。
 *
 * 职责：串起「单次即焚票据 WSS 媒体通道 + 原生无声屏幕采集 + 应用层拥塞控制」的完整会话生命周期：
 *   idle -> connecting -> awaitingConsent -> streaming -> stopping -> stopped / failed。
 *
 * 媒体通道：携带单次票据连接 /v1/media/screen，根 CA 按指纹单独落盘校验；
 * 采集与编码：全部在 libhcl_screen.so 原生层完成，绝不读取或发送任何音频数据；
 * 发送窗口：ScreenCongestionController 维护 0-3 级带回滞降级与在途确认窗口，
 *   6ms 帧泵轮询编码帧，ACK 到达即刻驱动窗口滑动，不等下一个泵周期；
 * 系统事件：授权弹窗通过、系统胶囊停止、取消授权、来电打断、隐私遮罩均由原生统计轮询感知并同步给电脑端。
 */

import hclScreen from 'libhcl_screen.so';
import { webSocket } from '@kit.NetworkKit';
import { fileIo } from '@kit.CoreFileKit';
import { cryptoFramework } from '@kit.CryptoArchitectureKit';
import { util } from '@kit.ArkTS';
import { BusinessError } from '@kit.BasicServicesKit';
import { common } from '@kit.AbilityKit';
import { hilog, hiTraceMeter } from '@kit.PerformanceAnalysisKit';
import { display } from '@kit.ArkUI';
import { ControlChannelManager } from '../discovery/ControlChannelManager';
import { StoredPairing, loadStoredPairing } from '../pairing/PairingAsset';
import {
  beginScreenKeepAlive,
  endScreenKeepAlive,
  registerContinuousTaskCancelHandler
} from '../services/BackgroundTransferService';
import { issueSingleUseWsTicket } from '../pairing/PairingConnection';
import {
  CongestionSnapshot,
  DegradationAction,
  FLAG_DROPPABLE,
  FLAG_PRIVACY_MASK,
  MEDIA_HEADER_BYTES,
  parseMediaHeader,
  ScreenAckPayload,
  ScreenCongestionController
} from './ScreenCongestionController';

export type ScreenSessionPhase = 'idle' | 'awaitingConsent' | 'connecting' | 'streaming' | 'stopping' | 'stopped' |
  'failed';

export type ScreenResolutionPreset = '720p' | '1080p';

export interface ScreenSessionUiState {
  phase: ScreenSessionPhase;
  statusText: string;
  resolutionText: string;
  fps: number;
  tsvcActive: boolean;
  degradationLevel: number;
  inFlightFrames: number;
  encodedFrames: number;
  sentFrames: number;
  droppedFrames: number;
  privacyMasked: boolean;
  ackWindowEnabled: boolean;
}

export type ScreenStateListener = (state: ScreenSessionUiState) => void;

interface ResolutionProfile {
  width: number;
  height: number;
  bitrate: number;
}

interface ScreenCapabilitiesRaw {
  codecName?: string;
  hardware?: boolean;
  tsvcSupported?: boolean;
}

interface ScreenCaptureStatsRaw {
  running?: boolean;
  captureState?: string;
  stopReason?: string;
  privacyMasked?: boolean;
  width?: number;
  height?: number;
  rotation?: number;
  tsvcActive?: boolean;
  degradationLevel?: number;
  encodedFrames?: number;
  keyFrames?: number;
  droppedNativeFrames?: number;
  queuedFrames?: number;
  totalBytes?: number;
  lastError?: number;
}

interface ScreenStartFrame {
  type: string;
  width: number;
  height: number;
  fps: number;
  bitrate: number;
  tsvc: boolean;
  displayWidth: number;
  displayHeight: number;
}

/** 默认屏幕快照：旋转角度与物理像素尺寸。 */
interface ScreenDisplaySnapshot {
  rotationDeg: number;
  width: number;
  height: number;
}

interface ScreenStopFrame {
  type: string;
  reason: string;
}

interface ScreenPrivacyFrame {
  type: string;
  masked: boolean;
}

interface ScreenServerFrame {
  type?: string;
  reason?: string;
  seq?: number;
  recvTsUs?: number;
  decodeUs?: number;
  convertUs?: number;
  droppedRender?: boolean;
}

/** 帧泵周期：6ms 轮询一次编码输出。 */
const pumpIntervalMs: number = 6;
/** 原生采集统计轮询周期。 */
const statsPollIntervalMs: number = 250;
/** 每轮帧泵最多轮询的编码帧数。 */
const maxPollFramesPerTick: number = 6;
/** 目标帧率。 */
const targetFps: number = 30;
/** 在途窗口最大帧数。 */
const maxInFlightFrames: number = 4;
/** 媒体通道连接建立超时。 */
const mediaOpenTimeoutMs: number = 8000;

function errorText(error: BusinessError): string {
  const code: number = typeof error.code === 'number' ? error.code : 0;
  const message: string = typeof error.message === 'string' ? error.message : '';
  if (code !== 0) {
    return `${code} ${message}`;
  }
  return message.length > 0 ? message : '未知错误';
}

function describeScreenStopReason(reason: string): string {
  switch (reason) {
    case 'CANCELED':
      return '用户取消了屏幕共享授权';
    case 'STOPPED_BY_USER':
      return '已通过系统状态栏停止共享';
    case 'STOPPED_BY_CALL':
      return '来电或通话中断了屏幕共享';
    case 'INTERRUPTED_BY_OTHER':
      return '被其他录屏或投屏应用中断';
    case 'STOPPED_BY_USER_SWITCHES':
      return '系统用户切换导致屏幕共享停止';
    case 'pc_operator_stop':
    case 'pc_stop':
      return '电脑端操作员主动结束了投屏';
    case 'window_closed':
      return '电脑端已关闭投屏窗口';
    case 'host_stopped':
      return '电脑端服务已停止';
    case 'host_stopping':
      return '电脑端服务正在停止';
    case 'replaced_by_new_session':
      return '已被新的投屏会话接管';
    case 'idle_timeout':
    case 'network_timeout':
      return '长时间无画面或心跳已超时断开';
    case 'device_revoked':
    case 'revoked':
      return '电脑端已撤销设备配对';
    case 'message_too_big':
      return '单帧数据超出媒体通道上限';
    case 'network_error':
      return '媒体网络连接中断';
    case 'phone_user_stop':
      return '手机端主动结束了屏幕共享';
    case 'system_stop':
      return '系统停止了屏幕采集';
    default:
      if (reason.startsWith('capture_error_')) {
        return '原生屏幕采集异常（' + reason.substring('capture_error_'.length) + '）';
      }
      if (reason.startsWith('encoder_error_')) {
        return '视频硬件编码异常（' + reason.substring('encoder_error_'.length) + '）';
      }
      return reason;
  }
}

export class ScreenShareSessionManager {
  private static instance: ScreenShareSessionManager | undefined = undefined;
  private readonly listeners: ScreenStateListener[] = [];
  private phase: ScreenSessionPhase = 'idle';
  private statusText: string = '';
  private resolutionPreset: ScreenResolutionPreset = '720p';
  private ackWindowEnabled: boolean = true;
  private ws: webSocket.WebSocket | undefined = undefined;
  private congestion: ScreenCongestionController | undefined = undefined;
  private pumpTimer: number = -1;
  private context: common.UIAbilityContext | undefined = undefined;
  private activeDeviceId: string = '';
  private activeTransferBegun: boolean = false;
  private screenKeepAliveBegun: boolean = false;
  private stopInFlight: boolean = false;
  private sessionGeneration: number = 0;
  private tsvcActive: boolean = false;
  private encodedFrames: number = 0;
  private sentFrames: number = 0;
  private lastStatsPollMs: number = 0;
  private lastMediaSendMs: number = 0;
  private privacyMaskedKnown: boolean = false;
  private lastPrivacyMasked: boolean = false;
  private traceTaskId: number = 0;
  private activeWidth: number = 720;
  private activeHeight: number = 1280;
  private pendingStartFrame: ScreenStartFrame | undefined = undefined;
  private startSent: boolean = false;
  private displayListenerRegistered: boolean = false;
  private readonly onDisplayChanged: (displayId: number) => void = (_displayId: number): void => {
    this.syncDisplayRotation();
  };

  private constructor() {
    // 目标电脑被撤销配对时立即停止会话，避免向已失配的电脑继续推流。
    ControlChannelManager.shared().onRevoked((deviceId: string) => {
      if (this.activeDeviceId.length === 0 || this.activeDeviceId !== deviceId) {
        return;
      }
      if (this.isSessionActive()) {
        this.stopInternal('电脑端已撤销配对，屏幕共享已停止。', 'stopped', false).catch(() => {
        });
      }
    });
    // 系统通知栏终止后台长时任务时优雅停止采集并通知电脑端。
    registerContinuousTaskCancelHandler(() => {
      if (this.isSessionActive()) {
        hilog.warn(0x0000, 'HclScreenSession', 'continuous_task_cancelled_stop_screen');
        this.stopInternal('系统已终止后台保活任务，屏幕共享已安全停止。', 'stopped', true).catch(() => {
        });
      }
    });
  }

  static shared(): ScreenShareSessionManager {
    if (ScreenShareSessionManager.instance === undefined) {
      ScreenShareSessionManager.instance = new ScreenShareSessionManager();
    }
    return ScreenShareSessionManager.instance;
  }

  addStateListener(listener: ScreenStateListener): void {
    if (this.listeners.indexOf(listener) < 0) {
      this.listeners.push(listener);
    }
  }

  removeStateListener(listener: ScreenStateListener): void {
    const index = this.listeners.indexOf(listener);
    if (index >= 0) {
      this.listeners.splice(index, 1);
    }
  }

  getState(): ScreenSessionUiState {
    return this.buildState();
  }

  getResolutionPreset(): ScreenResolutionPreset {
    return this.resolutionPreset;
  }

  /** 切换在途确认窗口开关（对照实验），下一次会话启动时生效。 */
  setAckWindowEnabled(enabled: boolean): void {
    this.ackWindowEnabled = enabled;
    this.notifyState();
  }

  /** 切换分辨率档位（720p / 1080p），下一次会话启动时生效。 */
  setResolutionPreset(preset: ScreenResolutionPreset): void {
    this.resolutionPreset = preset;
    this.notifyState();
  }

  async startSession(context: common.UIAbilityContext): Promise<void> {
    if (this.stopInFlight || this.isSessionActive()) {
      return;
    }
    // 在首个 await 前立即推进会话代际并切入 connecting，防止双击启动或与 stopInternal 交错导致 activeTransferCount 泄漏。
    this.sessionGeneration++;
    const currentGeneration: number = this.sessionGeneration;
    this.setPhase('connecting', '正在连接电脑媒体通道…');
    let pairing: StoredPairing | undefined = undefined;
    try {
      pairing = await loadStoredPairing();
    } catch (_) {
      pairing = undefined;
    }
    if (this.sessionGeneration !== currentGeneration || this.stopInFlight) {
      return;
    }
    if (pairing === undefined) {
      this.setPhase('failed', '尚未配对电脑，请先完成配对后再投屏。');
      return;
    }
    this.context = context;
    this.activeDeviceId = pairing.deviceId;
    this.tsvcActive = false;
    this.screenKeepAliveBegun = false;
    this.encodedFrames = 0;
    this.sentFrames = 0;
    this.lastMediaSendMs = 0;
    this.lastStatsPollMs = 0;
    this.privacyMaskedKnown = false;
    this.lastPrivacyMasked = false;
    this.pendingStartFrame = undefined;
    this.startSent = false;
    this.traceTaskId = 0;
    // 标记进行中传输：退回桌面或后台时控制连接不得被挂起断开。
    ControlChannelManager.shared().beginActiveTransfer();
    this.activeTransferBegun = true;
    try {
      const ticket = await issueSingleUseWsTicket(pairing);
      if (this.sessionGeneration !== currentGeneration) {
        return;
      }
      const caPath: string = this.writeMediaCa(context, pairing);
      await this.openMediaChannel(context, pairing, ticket.wsTicket, caPath, currentGeneration);
    } catch (error) {
      if (this.sessionGeneration !== currentGeneration) {
        return;
      }
      const text: string = errorText(error as BusinessError);
      await this.stopInternal('启动屏幕共享失败：' + text, 'failed', false);
    }
  }

  /** 统一幂等停止清理：清除定时器、通知服务端、停采集、停长时任务、解除传输标记并通知监听器。 */
  async stopSession(reason?: string): Promise<void> {
    const text: string = reason !== undefined && reason.length > 0 ? reason : '屏幕共享已停止。';
    await this.stopInternal(text, 'stopped', true);
  }

  private async openMediaChannel(context: common.UIAbilityContext, pairing: StoredPairing,
    wsTicket: string, caPath: string, currentGeneration: number): Promise<void> {
    if (this.sessionGeneration !== currentGeneration) {
      return;
    }
    const profile: ResolutionProfile = this.profileForPreset();
    const ws: webSocket.WebSocket = webSocket.createWebSocket();
    this.ws = ws;
    const opened: Promise<boolean> = new Promise<boolean>((resolve: (value: boolean) => void) => {
      let settled = false;
      let timerId = -1;
      const settle = (value: boolean): void => {
        if (!settled) {
          settled = true;
          if (timerId >= 0) {
            clearTimeout(timerId);
          }
          resolve(value);
        }
      };
      timerId = setTimeout(() => {
        settle(false);
      }, mediaOpenTimeoutMs);
      ws.on('open', () => {
        settle(true);
      });
      ws.on('message', (error: BusinessError, data: string | ArrayBuffer): void => {
        if (this.sessionGeneration !== currentGeneration) {
          return;
        }
        this.handleMediaMessage(error, data);
      });
      ws.on('close', () => {
        settle(false);
        if (this.sessionGeneration !== currentGeneration) {
          return;
        }
        this.handleMediaClosed();
      });
      ws.on('error', () => {
        settle(false);
        if (this.sessionGeneration !== currentGeneration) {
          return;
        }
        this.handleMediaClosed();
      });
    });
    const url: string = 'wss://' + pairing.address + ':' + pairing.port +
      '/v1/media/screen?ticket=' + encodeURIComponent(wsTicket);
    let created = false;
    try {
      created = await ws.connect(url, { caPath: caPath, proxy: 'no-proxy', pingInterval: 20, pongTimeout: 15 });
    } catch (_) {
      created = false;
    }
    if (this.sessionGeneration !== currentGeneration) {
      ws.close({ code: 1000, reason: 'screen session cancelled' }).catch(() => {
      });
      return;
    }
    if (!created) {
      throw new Error('媒体通道连接请求创建失败。');
    }
    const isOpen: boolean = await opened;
    if (this.sessionGeneration !== currentGeneration) {
      ws.close({ code: 1000, reason: 'screen session cancelled' }).catch(() => {
      });
      return;
    }
    if (!isOpen) {
      throw new Error('媒体通道连接失败或已超时。');
    }
    // 尽力启动 audioRecording 长时任务：重复启动或异常均不阻断投屏。
    let startedKeepAlive = false;
    try {
      await beginScreenKeepAlive(context);
      startedKeepAlive = true;
    } catch (_) {
    }
    if (this.sessionGeneration !== currentGeneration) {
      if (startedKeepAlive) {
        try {
          await endScreenKeepAlive(context);
        } catch (_) {
        }
      }
      ws.close({ code: 1000, reason: 'screen session cancelled' }).catch(() => {
      });
      return;
    }
    this.screenKeepAliveBegun = startedKeepAlive;
    // 探测 AVC 硬件编码器是否支持时间可分层编码（TSVC）。
    let tsvcSupported = false;
    try {
      const raw: string = hclScreen.probeCapabilities();
      const parsed: ScreenCapabilitiesRaw | null = JSON.parse(raw) as ScreenCapabilitiesRaw | null;
      if (parsed !== null && typeof parsed.tsvcSupported === 'boolean') {
        tsvcSupported = parsed.tsvcSupported;
      }
    } catch (_) {
    }
    this.congestion = new ScreenCongestionController(profile.bitrate, tsvcSupported, maxInFlightFrames,
      this.ackWindowEnabled);
    this.setPhase('awaitingConsent', '请在系统屏幕共享弹窗中点击允许');
    // 启动采集前读取屏幕快照，横屏状态下交换宽高以匹配实际显示方向。
    const displaySnap: ScreenDisplaySnapshot = this.readDisplaySnapshot();
    let actualWidth: number = profile.width;
    let actualHeight: number = profile.height;
    if (displaySnap.rotationDeg === 90 || displaySnap.rotationDeg === 270) {
      actualWidth = profile.height;
      actualHeight = profile.width;
    }
    this.activeWidth = actualWidth;
    this.activeHeight = actualHeight;
    let rc: number = 0;
    try {
      rc = hclScreen.startCapture(actualWidth, actualHeight, targetFps, profile.bitrate);
    } catch (error) {
      await this.stopInternal('原生屏幕采集初始化失败（' + errorText(error as BusinessError) + '）', 'failed', true);
      return;
    }
    if (rc < 0) {
      await this.stopInternal('原生屏幕采集初始化失败（错误码 ' + rc + '）', 'failed', true);
      return;
    }
    // 采集成功后同步初始旋转角度到原生编码侧。
    try {
      hclScreen.setDisplayRotation(displaySnap.rotationDeg);
    } catch (_) {
    }
    // 注册屏幕变化监听，旋转时自动重设编码角度。
    try {
      if (!this.displayListenerRegistered) {
        display.on('change', this.onDisplayChanged);
        this.displayListenerRegistered = true;
      }
    } catch (_) {
    }
    // H13：仅暂存 screen.start，待用户在系统弹窗中点击允许（STARTED/streaming）或首帧到达前再发送，
    // 防止用户尚未授权或点击取消时 Windows 提前弹出黑屏投屏窗。
    this.pendingStartFrame = {
      type: 'screen.start',
      width: actualWidth,
      height: actualHeight,
      fps: targetFps,
      bitrate: profile.bitrate,
      tsvc: tsvcSupported,
      displayWidth: displaySnap.width,
      displayHeight: displaySnap.height
    };
    this.startSent = false;
    this.lastMediaSendMs = Date.now();
    this.pumpTimer = setInterval(() => {
      this.pumpOnce();
    }, pumpIntervalMs);
    this.notifyState();
  }

  private emitPendingStartFrameIfNeeded(): void {
    if (this.startSent || this.pendingStartFrame === undefined) {
      return;
    }
    this.startSent = true;
    const payload = JSON.stringify(this.pendingStartFrame);
    this.pendingStartFrame = undefined;
    this.lastMediaSendMs = Date.now();
    this.sendText(payload);
  }

  private async stopInternal(statusText: string, phase: ScreenSessionPhase,
    notifyServer: boolean): Promise<void> {
    if (this.stopInFlight || !this.isSessionActive()) {
      return;
    }
    this.stopInFlight = true;
    this.sessionGeneration++;
    this.phase = 'stopping';
    try {
      if (this.pumpTimer >= 0) {
        clearInterval(this.pumpTimer);
        this.pumpTimer = -1;
      }
      if (this.displayListenerRegistered) {
        this.displayListenerRegistered = false;
        try {
          display.off('change', this.onDisplayChanged);
        } catch (_) {
        }
      }
      const ws: webSocket.WebSocket | undefined = this.ws;
      this.ws = undefined;
      if (ws !== undefined) {
        if (notifyServer && this.startSent) {
          const frame: ScreenStopFrame = { type: 'screen.stop', reason: 'phone_user_stop' };
          ws.send(JSON.stringify(frame)).catch(() => {
          });
        }
        ws.close({ code: 1000, reason: 'screen session stopped' }).catch(() => {
        });
      }
      this.pendingStartFrame = undefined;
      this.startSent = false;
      try {
        hclScreen.stopCapture();
      } catch (_) {
      }
      const context: common.UIAbilityContext | undefined = this.context;
      this.context = undefined;
      // 仅在本次会话确实启动过屏幕保活时才结束，避免与并发的文件传输长时任务互相误停。
      if (this.screenKeepAliveBegun) {
        this.screenKeepAliveBegun = false;
        if (context !== undefined) {
          try {
            await endScreenKeepAlive(context);
          } catch (_) {
          }
        }
      }
      if (this.activeTransferBegun) {
        this.activeTransferBegun = false;
        ControlChannelManager.shared().endActiveTransfer();
      }
      this.congestion = undefined;
      this.activeDeviceId = '';
      this.setPhase(phase, statusText);
    } finally {
      this.stopInFlight = false;
    }
  }

  /** 6ms 帧泵：批量轮询编码帧入队，随后按在途窗口弹出待发帧发送，并周期轮询原生统计。 */
  private pumpOnce(): void {
    const congestion: ScreenCongestionController | undefined = this.congestion;
    if (congestion === undefined) {
      return;
    }
    const nowMs: number = Date.now();
    for (let index = 0; index < maxPollFramesPerTick; index++) {
      let frame: ArrayBuffer | undefined = undefined;
      try {
        frame = hclScreen.pollEncodedFrame();
      } catch (_) {
        break;
      }
      if (frame === undefined) {
        break;
      }
      this.traceTaskId++;
      hiTraceMeter.startTrace('HclScreenEnqueue', this.traceTaskId);
      const action: DegradationAction = congestion.enqueueEncodedFrame(frame, nowMs);
      hiTraceMeter.finishTrace('HclScreenEnqueue', this.traceTaskId);
      this.applyDegradation(action);
    }
    this.flushSendableFrames(nowMs);
    // 等待用户阅读授权弹窗及流式画面静止期间每 10 秒补发保活消息，避免触发服务端 30 秒空闲超时。
    if ((this.phase === 'streaming' || this.phase === 'awaitingConsent') && nowMs - this.lastMediaSendMs >= 10000) {
      this.lastMediaSendMs = nowMs;
      this.sendText('{"type":"screen.keepalive"}');
    }
    if (nowMs - this.lastStatsPollMs >= statsPollIntervalMs) {
      this.lastStatsPollMs = nowMs;
      this.pollStats();
    }
  }

  private flushSendableFrames(nowMs: number): void {
    const congestion: ScreenCongestionController | undefined = this.congestion;
    const ws: webSocket.WebSocket | undefined = this.ws;
    if (congestion === undefined || ws === undefined) {
      return;
    }
    const frames: ArrayBuffer[] = congestion.popSendableFrames(nowMs);
    if (frames.length > 0 && !this.startSent) {
      // 首帧在 250ms 统计轮询前即已产出时，立即补发 screen.start 并切入 streaming，保证首帧前控制帧严格先到。
      this.emitPendingStartFrameIfNeeded();
      if (this.phase === 'awaitingConsent') {
        this.setPhase('streaming', '正在向电脑投屏…');
      }
    }
    const sendGen: number = this.sessionGeneration;
    let sentAny: boolean = false;
    for (let index = 0; index < frames.length; index++) {
      const frame: ArrayBuffer = frames[index];
      const hdr = parseMediaHeader(frame);
      const seq: number = hdr.valid ? hdr.seq : 0;
      const isPurePrivacy: boolean = hdr.valid && hdr.flags === FLAG_PRIVACY_MASK &&
        frame.byteLength === MEDIA_HEADER_BYTES;
      const wasReferenceFrame: boolean = hdr.valid && !isPurePrivacy && (hdr.flags & FLAG_DROPPABLE) === 0;
      const onFailure = (detail: string): void => {
        if (this.sessionGeneration === sendGen && this.congestion === congestion) {
          hilog.warn(0x0000, 'HclScreenSession', 'media_ws_send_failed seq=%{public}d ref=%{public}d err=%{public}s',
            seq, wasReferenceFrame ? 1 : 0, detail);
          const action = congestion.onSendFailed(seq, wasReferenceFrame, Date.now());
          this.applyDegradation(action);
        }
      };
      try {
        ws.send(frame).then((ok: boolean) => {
          if (this.sessionGeneration !== sendGen || this.congestion !== congestion) {
            return;
          }
          if (ok) {
            this.sentFrames++;
          } else {
            onFailure('returned_false');
          }
        }).catch((err: BusinessError) => {
          onFailure(errorText(err));
        });
        sentAny = true;
      } catch (syncErr) {
        onFailure(errorText(syncErr as BusinessError));
      }
    }
    if (sentAny) {
      this.lastMediaSendMs = nowMs;
    }
  }

  /** 轮询原生采集统计：感知授权通过、隐私遮罩切换与各类系统停止事件。 */
  private pollStats(): void {
    let raw: string = '';
    try {
      raw = hclScreen.getCaptureStats();
    } catch (_) {
      return;
    }
    let stats: ScreenCaptureStatsRaw | null = null;
    try {
      stats = JSON.parse(raw) as ScreenCaptureStatsRaw | null;
    } catch (_) {
      return;
    }
    if (stats === null) {
      return;
    }
    if (typeof stats.tsvcActive === 'boolean') {
      this.tsvcActive = stats.tsvcActive;
    }
    if (typeof stats.encodedFrames === 'number') {
      this.encodedFrames = stats.encodedFrames;
    }
    if (this.phase === 'streaming') {
      const congestion: ScreenCongestionController | undefined = this.congestion;
      if (congestion !== undefined) {
        const action: DegradationAction = congestion.evaluate(Date.now());
        this.applyDegradation(action);
      }
    }
    const captureState: string = typeof stats.captureState === 'string' ? stats.captureState : '';
    if ((captureState === 'STARTED' || captureState === 'streaming') && this.phase === 'awaitingConsent') {
      this.emitPendingStartFrameIfNeeded();
      this.setPhase('streaming', '正在向电脑投屏…');
    }
    if (typeof stats.privacyMasked === 'boolean') {
      if (!this.privacyMaskedKnown) {
        this.privacyMaskedKnown = true;
        this.lastPrivacyMasked = stats.privacyMasked;
      } else if (stats.privacyMasked !== this.lastPrivacyMasked) {
        this.lastPrivacyMasked = stats.privacyMasked;
        if (this.startSent) {
          const frame: ScreenPrivacyFrame = { type: 'screen.privacy', masked: stats.privacyMasked };
          this.sendText(JSON.stringify(frame));
        }
      }
    }
    const running: boolean = stats.running === true;
    const stopReason: string = typeof stats.stopReason === 'string' ? stats.stopReason : '';
    if (!running && (this.phase !== 'awaitingConsent' || stopReason.length > 0)) {
      if (this.startSent) {
        const frame: ScreenStopFrame = {
          type: 'screen.stop',
          reason: stopReason.length > 0 ? stopReason : 'system_stop'
        };
        this.sendText(JSON.stringify(frame));
      }
      const describe: string = stopReason.length > 0
        ? '屏幕共享已结束：' + describeScreenStopReason(stopReason)
        : '屏幕共享已结束。';
      this.stopInternal(describe, 'stopped', false).catch(() => {
      });
      return;
    }
    this.notifyState();
  }

  private handleMediaMessage(error: BusinessError, data: string | ArrayBuffer): void {
    if (error !== undefined && error !== null) {
      return;
    }
    if (typeof data !== 'string') {
      return;
    }
    let frame: ScreenServerFrame | null = null;
    try {
      frame = JSON.parse(data) as ScreenServerFrame | null;
    } catch (_) {
      return;
    }
    if (frame === null || typeof frame.type !== 'string' || frame.type.length === 0) {
      return;
    }
    if (frame.type === 'screen.ack') {
      this.handleAckFrame(frame);
      return;
    }
    if (frame.type === 'screen.stop') {
      const reason: string = typeof frame.reason === 'string' && frame.reason.length > 0 ?
        frame.reason : 'pc_stop';
      this.stopInternal('屏幕共享已结束：' + describeScreenStopReason(reason), 'stopped', false).catch(() => {
      });
    }
  }

  private handleAckFrame(frame: ScreenServerFrame): void {
    const congestion: ScreenCongestionController | undefined = this.congestion;
    if (congestion === undefined) {
      return;
    }
    const ack: ScreenAckPayload = {
      type: frame.type,
      seq: frame.seq,
      recvTsUs: frame.recvTsUs,
      decodeUs: frame.decodeUs,
      convertUs: frame.convertUs,
      droppedRender: frame.droppedRender
    };
    const action: DegradationAction = congestion.onAckReceived(ack, Date.now());
    this.applyDegradation(action);
    // ACK 到达即刻驱动窗口滑动，不等下一个帧泵周期。
    this.flushSendableFrames(Date.now());
    // 仅在降级动作发生变化时刷新界面，避免每帧确认都触发界面重绘。
    if (action.changed) {
      this.notifyState();
    }
  }

  private handleMediaClosed(): void {
    if (this.isSessionActive()) {
      this.stopInternal('媒体通道已断开，屏幕共享已自动停止。', 'failed', false).catch(() => {
      });
    }
  }

  private applyDegradation(action: DegradationAction): void {
    if (action.changed) {
      try {
        hclScreen.setDegradationParams(action.level, action.maxFps, action.qpMin, action.targetBitrate);
      } catch (_) {
      }
    }
    if (action.requestKeyFrame) {
      try {
        hclScreen.requestKeyFrame();
      } catch (_) {
      }
    }
  }

  private sendText(text: string): void {
    const ws: webSocket.WebSocket | undefined = this.ws;
    if (ws === undefined) {
      return;
    }
    try {
      ws.send(text).catch(() => {
      });
    } catch (_) {
    }
  }

  /** 按 SHA-256(caDer) 前 12 位十六进制指纹写出的媒体通道专属根 CA PEM 文件路径。 */
  private writeMediaCa(context: common.UIAbilityContext, pairing: StoredPairing): string {
    const hash12: string = this.computeCaHash12(pairing.caDer);
    const caPath: string = context.filesDir + '/media-ca-' + pairing.deviceId + '-' + hash12 + '.pem';
    const file: fileIo.File = fileIo.openSync(caPath,
      fileIo.OpenMode.CREATE | fileIo.OpenMode.READ_WRITE | fileIo.OpenMode.TRUNC);
    try {
      fileIo.writeSync(file.fd, this.buildCaPem(pairing.caDer));
    } finally {
      fileIo.closeSync(file.fd);
    }
    return caPath;
  }

  private computeCaHash12(caDer: string): string {
    const md: cryptoFramework.Md = cryptoFramework.createMd('SHA256');
    const input: cryptoFramework.DataBlob = {
      data: new util.TextEncoder().encodeInto(caDer.replace(/\s/g, ''))
    };
    md.updateSync(input);
    const digest: cryptoFramework.DataBlob = md.digestSync();
    let hex = '';
    for (let index = 0; index < 6 && index < digest.data.length; index++) {
      const value = digest.data[index];
      hex += value < 16 ? '0' + value.toString(16) : value.toString(16);
    }
    return hex;
  }

  private buildCaPem(caDer: string): string {
    const normalized: string = caDer.replace(/\s/g, '');
    const lines = normalized.match(/.{1,64}/g) ?? [];
    return '-----BEGIN CERTIFICATE-----\n' + lines.join('\n') + '\n-----END CERTIFICATE-----\n';
  }

  private readDisplaySnapshot(): ScreenDisplaySnapshot {
    try {
      const defaultDisplay: display.Display = display.getDefaultDisplaySync();
      let rotationDeg: number = 0;
      if (defaultDisplay.rotation === 1) {
        rotationDeg = 90;
      } else if (defaultDisplay.rotation === 2) {
        rotationDeg = 180;
      } else if (defaultDisplay.rotation === 3) {
        rotationDeg = 270;
      }
      return { rotationDeg: rotationDeg, width: defaultDisplay.width, height: defaultDisplay.height };
    } catch (_) {
      // 读取失败时回退为 0 度与零尺寸。
      return { rotationDeg: 0, width: 0, height: 0 };
    }
  }

  private syncDisplayRotation(): number {
    const snapshot: ScreenDisplaySnapshot = this.readDisplaySnapshot();
    try {
      hclScreen.setDisplayRotation(snapshot.rotationDeg);
    } catch (_) {
    }
    return snapshot.rotationDeg;
  }

  private profileForPreset(): ResolutionProfile {
    if (this.resolutionPreset === '1080p') {
      return { width: 1088, height: 1920, bitrate: 6000000 };
    }
    return { width: 720, height: 1280, bitrate: 4000000 };
  }

  private isSessionActive(): boolean {
    return this.phase === 'connecting' || this.phase === 'awaitingConsent' || this.phase === 'streaming';
  }

  private setPhase(phase: ScreenSessionPhase, statusText: string): void {
    this.phase = phase;
    this.statusText = statusText;
    this.notifyState();
  }

  private buildState(): ScreenSessionUiState {
    const profile: ResolutionProfile = this.profileForPreset();
    const congestion: ScreenCongestionController | undefined = this.congestion;
    const nowMs: number = Date.now();
    let inFlightFrames = 0;
    let degradationLevel = 0;
    let droppedFrames = 0;
    if (congestion !== undefined) {
      const snapshot: CongestionSnapshot = congestion.getSnapshot(nowMs);
      inFlightFrames = snapshot.inFlightFrames;
      degradationLevel = snapshot.level;
      droppedFrames = snapshot.droppedFrames;
    }
    const state: ScreenSessionUiState = {
      phase: this.phase,
      statusText: this.statusText,
      resolutionText: this.isSessionActive() ? `${this.activeWidth}x${this.activeHeight}` :
        `${profile.width}x${profile.height}`,
      fps: targetFps,
      tsvcActive: this.tsvcActive,
      degradationLevel: degradationLevel,
      inFlightFrames: inFlightFrames,
      encodedFrames: this.encodedFrames,
      sentFrames: this.sentFrames,
      droppedFrames: droppedFrames,
      privacyMasked: this.lastPrivacyMasked,
      ackWindowEnabled: this.ackWindowEnabled
    };
    return state;
  }

  private notifyState(): void {
    const state: ScreenSessionUiState = this.buildState();
    for (let index = 0; index < this.listeners.length; index++) {
      this.listeners[index](state);
    }
  }
}
