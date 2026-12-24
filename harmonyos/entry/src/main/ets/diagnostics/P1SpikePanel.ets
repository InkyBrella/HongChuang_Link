/**
 * @file 阶段 P1 屏幕采集硬编与后台长时任务探针面板，含离开自动停止保护。
 */
import { backgroundTaskManager } from '@kit.BackgroundTasksKit';
import { common, WantAgent, wantAgent } from '@kit.AbilityKit';
import { notificationManager } from '@kit.NotificationKit';
import { fileIo } from '@kit.CoreFileKit';
import { http } from '@kit.NetworkKit';
import { rcp } from '@kit.RemoteCommunicationKit';
import { util } from '@kit.ArkTS';
import { BusinessError } from '@kit.BasicServicesKit';
import { hilog } from '@kit.PerformanceAnalysisKit';
import * as hclScreenSpike from 'libhcl_screen_spike.so';
import { testM0ControlWebSocket } from '../pairing/M0WebSocketProbe';
import { pillGlass } from '../components/ImmersiveGlass';

interface SpikeStatsPayload {
  running?: boolean;
}

interface MatrixInputRaw {
  baseUrl?: string;
  address?: string;
  port?: number | string;
  caDerA?: string;
  pinA?: string;
  caDerB?: string;
  pinB?: string;
}

interface MatrixInput {
  baseUrl: string;
  address: string;
  port: string;
  caDerA: string;
  pinA: string;
  caDerB: string;
  pinB: string;
}

interface ConnStatsPayload {
  tcpConnections?: number;
}

interface ProbeOutcome {
  outcome: string;
  statusCode: number;
  body: string;
  message: string;
}

interface MatrixStepResult {
  step: number;
  name: string;
  expectation: string;
  outcome: string;
  detail: string;
  durationMs: number;
}

interface TrustMatrixReport {
  startedAtMs: number;
  finishedAtMs: number;
  baseUrl: string;
  steps: MatrixStepResult[];
}

interface BgDataTransferSummary {
  notificationEnabled: boolean;
  ticks: number;
  totalDurationMs: number;
  maxTickGapMs: number;
  tickTimestampsMs: number[];
}

const emptyHeaders: Record<string, string> = {};

function buildCaPem(caDer: string): string {
  const normalized = caDer.replace(/\s/g, '');
  const lines = normalized.match(/.{1,64}/g) ?? [];
  return '-----BEGIN CERTIFICATE-----\n' + lines.join('\n') + '\n-----END CERTIFICATE-----\n';
}

function isTlsErrorCode(code: number): boolean {
  if (code === 2300058 || code === 2300059 || code === 2300060 || code === 2300077) {
    return true;
  }
  return code === 1007900003 || code === 1007900035 || code === 1007900090;
}

function errorText(error: BusinessError): string {
  const code = typeof error.code === 'number' ? error.code : 0;
  const message = typeof error.message === 'string' ? error.message : '';
  if (code !== 0) {
    return `${code} ${message}`;
  }
  return message.length > 0 ? message : '未知错误';
}

async function httpGetProbe(url: string, caPem: string, pin: string | undefined,
  headers: Record<string, string>): Promise<ProbeOutcome> {
  const options: http.HttpRequestOptions = {
    method: http.RequestMethod.GET,
    expectDataType: http.HttpDataType.STRING,
    usingCache: false,
    usingProxy: false,
    connectTimeout: 6000,
    readTimeout: 6000,
    maxLimit: 16384,
    maxRedirects: 0,
    header: headers,
    caData: caPem
  };
  if (pin !== undefined && pin.length > 0) {
    options.certificatePinning = { publicKeyHash: pin, hashAlgorithm: 'SHA-256' };
  }
  const request = http.createHttp();
  try {
    const response = await request.request(url, options);
    const body = typeof response.result === 'string' ? response.result : '';
    return {
      outcome: response.responseCode === http.ResponseCode.OK ? '200-ok' : `http-${response.responseCode}`,
      statusCode: response.responseCode,
      body: body,
      message: ''
    };
  } catch (error) {
    const code = (error as BusinessError).code;
    return {
      outcome: isTlsErrorCode(code) ? 'tls-error' : `error-${code}`,
      statusCode: 0,
      body: '',
      message: errorText(error as BusinessError)
    };
  } finally {
    request.destroy();
  }
}

function createRcpSession(caPem: string, pin: string): rcp.Session {
  return rcp.createSession({
    requestConfiguration: {
      proxy: 'no-proxy',
      transfer: { autoRedirect: false, timeout: { connectMs: 6000, transferMs: 6000 } },
      security: {
        remoteValidation: { content: caPem },
        certificatePinning: { kind: 'public-key', publicKeyHash: pin, hashAlgorithm: 'SHA-256' }
      }
    }
  });
}

async function rcpSessionGet(session: rcp.Session, url: string): Promise<ProbeOutcome> {
  try {
    const request = new rcp.Request(url, 'GET');
    const response = await session.fetch(request);
    const body = response.toString() ?? '';
    return {
      outcome: response.statusCode === 200 ? '200-ok' : `http-${response.statusCode}`,
      statusCode: response.statusCode,
      body: body,
      message: ''
    };
  } catch (error) {
    const code = (error as BusinessError).code;
    return {
      outcome: isTlsErrorCode(code) ? 'tls-error' : `error-${code}`,
      statusCode: 0,
      body: '',
      message: errorText(error as BusinessError)
    };
  }
}

function parseTcpConnections(body: string): number {
  try {
    const parsed = JSON.parse(body) as ConnStatsPayload | null;
    if (parsed !== null && typeof parsed.tcpConnections === 'number') {
      return parsed.tcpConnections;
    }
  } catch (_) {
  }
  return -1;
}

function describeProbeOutcome(probe: ProbeOutcome): string {
  if (probe.statusCode === 0) {
    return probe.message.length > 0 ? probe.message : probe.outcome;
  }
  return probe.body.replace(/\s+/g, ' ').substring(0, 160);
}

function readTextFile(path: string): string {
  const file = fileIo.openSync(path, fileIo.OpenMode.READ_ONLY);
  try {
    const stat = fileIo.statSync(file.fd);
    const buffer = new ArrayBuffer(stat.size);
    fileIo.readSync(file.fd, buffer);
    return util.TextDecoder.create('utf-8').decodeToString(new Uint8Array(buffer));
  } finally {
    fileIo.closeSync(file.fd);
  }
}

function writeTextFile(path: string, content: string): void {
  const file = fileIo.openSync(path,
    fileIo.OpenMode.CREATE | fileIo.OpenMode.READ_WRITE | fileIo.OpenMode.TRUNC);
  try {
    fileIo.writeSync(file.fd, content);
  } finally {
    fileIo.closeSync(file.fd);
  }
}

@Component
export struct P1SpikePanel {
  @State private encoderProbe: string = '';
  @State private keepAudioTask: boolean = true;
  @State private isSpiking: boolean = false;
  @State private spikeStatus: string = '';
  @State private spikeStats: string = '';
  @State private isTestingBg: boolean = false;
  @State private bgStatus: string = '';
  @State private isRunningMatrix: boolean = false;
  @State private matrixStatus: string = '';
  @State private matrixLines: string[] = [];
  private statsTimerId: number = -1;

  aboutToDisappear(): void {
    if (this.statsTimerId >= 0) {
      clearInterval(this.statsTimerId);
      this.statsTimerId = -1;
    }
    if (this.isSpiking) {
      // 离开预研页时兜底清理屏幕采集与长时任务，避免后台遗留。
      this.isSpiking = false;
      try {
        hclScreenSpike.stopScreenSpike();
      } catch (_) {
      }
      const ctx = this.getUIContext().getHostContext();
      if (ctx !== undefined) {
        this.stopBackgroundTaskQuietly(ctx);
      }
    }
  }

  private delayMs(ms: number): Promise<void> {
    return new Promise<void>((resolve) => {
      setTimeout(() => {
        resolve();
      }, ms);
    });
  }

  private async buildWantAgent(context: common.UIAbilityContext): Promise<WantAgent> {
    const info: wantAgent.WantAgentInfo = {
      wants: [{
        bundleName: context.abilityInfo.bundleName,
        abilityName: context.abilityInfo.name
      }],
      operationType: wantAgent.OperationType.START_ABILITY,
      requestCode: 0
    };
    return await wantAgent.getWantAgent(info);
  }

  private async stopBackgroundTaskQuietly(context: common.Context): Promise<void> {
    try {
      await backgroundTaskManager.stopBackgroundRunning(context);
    } catch (_) {
    }
  }

  private probeEncoders(): void {
    try {
      this.encoderProbe = hclScreenSpike.probeEncoderCapabilities();
      this.spikeStatus = '已读取编码器能力。';
    } catch (error) {
      this.encoderProbe = '';
      this.spikeStatus = '读取编码器能力失败：' + errorText(error as BusinessError);
    }
  }

  private async startScreenSpikeProbe(): Promise<void> {
    if (this.isSpiking) {
      return;
    }
    const context = this.getUIContext().getHostContext();
    if (context === undefined) {
      this.spikeStatus = '暂时无法启动录屏预研。';
      return;
    }
    this.isSpiking = true;
    this.spikeStats = '';
    this.spikeStatus = '正在启动录屏硬编预研…';
    if (this.keepAudioTask) {
      try {
        const agent = await this.buildWantAgent(context as common.UIAbilityContext);
        await backgroundTaskManager.startBackgroundRunning(context,
          backgroundTaskManager.BackgroundMode.AUDIO_RECORDING, agent);
        this.spikeStatus = 'audioRecording 长时任务已开启。';
      } catch (error) {
        const text = errorText(error as BusinessError);
        hilog.error(0x0000, 'HclP1Spike', 'start audioRecording task failed: %{public}s', text);
        this.spikeStatus = 'audioRecording 长时任务开启失败（不阻断预研）：' + text;
      }
    }
    let rc = 0;
    try {
      rc = hclScreenSpike.startScreenSpike(context.filesDir + '/p1-screen-spike.h264', 720, 1280);
    } catch (error) {
      this.isSpiking = false;
      this.spikeStatus = '启动录屏失败：' + errorText(error as BusinessError);
      await this.stopBackgroundTaskQuietly(context);
      return;
    }
    this.spikeStatus = `startScreenSpike 返回 ${rc}，正在轮询编码统计…`;
    this.statsTimerId = setInterval(() => {
      this.pollSpikeStats(context);
    }, 1000);
  }

  private pollSpikeStats(context: common.Context): void {
    let stats = '';
    try {
      stats = hclScreenSpike.getScreenSpikeStats();
    } catch (_) {
      return;
    }
    this.spikeStats = stats;
    let parsed: SpikeStatsPayload | null = null;
    try {
      parsed = JSON.parse(stats) as SpikeStatsPayload | null;
    } catch (_) {
      parsed = null;
    }
    if (parsed !== null && parsed.running === false && this.isSpiking) {
      this.finishSpikeProbe(context, stats).catch(() => {
      });
    }
  }

  private async finishSpikeProbe(context: common.Context, stats: string): Promise<void> {
    if (this.statsTimerId >= 0) {
      clearInterval(this.statsTimerId);
      this.statsTimerId = -1;
    }
    this.isSpiking = false;
    await this.stopBackgroundTaskQuietly(context);
    try {
      writeTextFile(context.filesDir + '/p1-screen-spike.json', stats);
      this.spikeStatus = '录屏已结束，报告已写入 p1-screen-spike.json。';
    } catch (_) {
      this.spikeStatus = '录屏已结束，但报告写入失败。';
    }
  }

  private async stopScreenSpikeProbe(): Promise<void> {
    const context = this.getUIContext().getHostContext();
    if (context === undefined) {
      this.spikeStatus = '暂时无法停止录屏预研。';
      return;
    }
    if (this.statsTimerId >= 0) {
      clearInterval(this.statsTimerId);
      this.statsTimerId = -1;
    }
    let stopResult = '';
    try {
      stopResult = hclScreenSpike.stopScreenSpike();
    } catch (error) {
      stopResult = 'stopScreenSpike 失败：' + errorText(error as BusinessError);
    }
    let stats = this.spikeStats;
    try {
      const fresh: string = hclScreenSpike.getScreenSpikeStats();
      if (fresh.length > 0) {
        stats = fresh;
      }
    } catch (_) {
    }
    this.isSpiking = false;
    await this.stopBackgroundTaskQuietly(context);
    try {
      writeTextFile(context.filesDir + '/p1-screen-spike.json', stats);
      this.spikeStatus = '已停止录屏，报告已写入 p1-screen-spike.json。' +
        (stopResult.length > 0 ? `（${stopResult}）` : '');
    } catch (_) {
      this.spikeStatus = '已停止录屏，但报告写入失败。';
    }
  }

  private async runDataTransferProbe(): Promise<void> {
    if (this.isTestingBg) {
      return;
    }
    const context = this.getUIContext().getHostContext();
    if (context === undefined) {
      this.bgStatus = '暂时无法启动后台任务测试。';
      return;
    }
    this.isTestingBg = true;
    try {
      let notificationEnabled = true;
      this.bgStatus = '正在申请通知授权…';
      try {
        await notificationManager.requestEnableNotification(context as common.UIAbilityContext);
      } catch (_) {
        notificationEnabled = false;
        this.bgStatus = '通知授权未开启，继续测试 dataTransfer 长时任务…';
      }
      try {
        const agent = await this.buildWantAgent(context as common.UIAbilityContext);
        await backgroundTaskManager.startBackgroundRunning(context,
          backgroundTaskManager.BackgroundMode.DATA_TRANSFER, agent);
      } catch (error) {
        const text = errorText(error as BusinessError);
        hilog.error(0x0000, 'HclP1Spike', 'start dataTransfer task failed: %{public}s', text);
        this.bgStatus = 'dataTransfer 长时任务开启失败（继续测试）：' + text;
      }
      const tickTimestamps: number[] = [];
      const startedAtMs = Date.now();
      for (let i = 1; i <= 15; i++) {
        try {
          const request: notificationManager.NotificationRequest = {
            id: 1010,
            content: {
              notificationContentType: notificationManager.ContentType.NOTIFICATION_CONTENT_BASIC_TEXT,
              normal: {
                title: 'dataTransfer 长时任务预研',
                text: `后台心跳 ${i}/15`
              }
            }
          };
          await notificationManager.publish(request);
        } catch (_) {
        }
        tickTimestamps.push(Date.now());
        this.bgStatus = `dataTransfer 长时任务心跳 ${i}/15`;
        await this.delayMs(1000);
      }
      const finishedAtMs = Date.now();
      let maxTickGapMs = 0;
      for (let i = 1; i < tickTimestamps.length; i++) {
        const gap = tickTimestamps[i] - tickTimestamps[i - 1];
        if (gap > maxTickGapMs) {
          maxTickGapMs = gap;
        }
      }
      const summary: BgDataTransferSummary = {
        notificationEnabled: notificationEnabled,
        ticks: tickTimestamps.length,
        totalDurationMs: finishedAtMs - startedAtMs,
        maxTickGapMs: maxTickGapMs,
        tickTimestampsMs: tickTimestamps
      };
      try {
        writeTextFile(context.filesDir + '/p1-bg-datatransfer.json', JSON.stringify(summary));
      } catch (_) {
      }
      await this.stopBackgroundTaskQuietly(context);
      this.bgStatus = `后台任务测试完成：共 ${summary.ticks} 次心跳，总耗时 ${summary.totalDurationMs}ms，` +
        `最大心跳间隔 ${summary.maxTickGapMs}ms，报告已写入 p1-bg-datatransfer.json。`;
    } finally {
      this.isTestingBg = false;
    }
  }

  private parseMatrixInput(raw: string): MatrixInput | undefined {
    let parsed: MatrixInputRaw | null = null;
    try {
      parsed = JSON.parse(raw) as MatrixInputRaw | null;
    } catch (_) {
      return undefined;
    }
    if (parsed === null) {
      return undefined;
    }
    const baseUrl = typeof parsed.baseUrl === 'string' ? parsed.baseUrl.trim() : '';
    const address = typeof parsed.address === 'string' ? parsed.address.trim() : '';
    const port = typeof parsed.port === 'number' && Number.isFinite(parsed.port)
      ? parsed.port.toString()
      : (typeof parsed.port === 'string' ? parsed.port.trim() : '');
    const caDerA = typeof parsed.caDerA === 'string' ? parsed.caDerA.replace(/\s/g, '') : '';
    const pinA = typeof parsed.pinA === 'string' ? parsed.pinA.trim() : '';
    const caDerB = typeof parsed.caDerB === 'string' ? parsed.caDerB.replace(/\s/g, '') : '';
    const pinB = typeof parsed.pinB === 'string' ? parsed.pinB.trim() : '';
    if (baseUrl.length === 0 || address.length === 0 || port.length === 0 ||
      caDerA.length === 0 || pinA.length === 0 || caDerB.length === 0 || pinB.length === 0) {
      return undefined;
    }
    return {
      baseUrl: baseUrl,
      address: address,
      port: port,
      caDerA: caDerA,
      pinA: pinA,
      caDerB: caDerB,
      pinB: pinB
    };
  }

  private recordStep(steps: MatrixStepResult[], step: number, name: string, expectation: string,
    outcome: string, detail: string, durationMs: number): void {
    steps.push({
      step: step,
      name: name,
      expectation: expectation,
      outcome: outcome,
      detail: detail,
      durationMs: durationMs
    });
    const line = `步骤 ${step} ${name}：${outcome}` + (detail.length > 0 ? `（${detail}）` : '');
    this.matrixLines = this.matrixLines.concat([line]);
    this.matrixStatus = `已执行 ${steps.length}/8 步。`;
  }

  private async runTrustMatrix(): Promise<void> {
    if (this.isRunningMatrix) {
      return;
    }
    const context = this.getUIContext().getHostContext();
    if (context === undefined || context.applicationInfo.debug !== true) {
      this.matrixStatus = '信任隔离矩阵仅限 Debug 调试构建执行。';
      return;
    }
    let raw = '';
    try {
      raw = readTextFile(context.filesDir + '/p1-matrix-input.json');
    } catch (_) {
      this.matrixStatus = '无法读取 p1-matrix-input.json，请先在应用沙箱放置输入文件。';
      return;
    }
    const input = this.parseMatrixInput(raw);
    if (input === undefined) {
      this.matrixStatus = 'p1-matrix-input.json 缺少必需字段（baseUrl/address/port/caDerA/pinA/caDerB/pinB）。';
      return;
    }
    this.isRunningMatrix = true;
    this.matrixLines = [];
    const steps: MatrixStepResult[] = [];
    const reportStartedAtMs: number = Date.now();
    const connStatsUrl = input.baseUrl.replace(/\/+$/, '') + '/v1/probe/conn-stats';
    const caPemA = buildCaPem(input.caDerA);
    const caPemB = buildCaPem(input.caDerB);
    const closeHeaders: Record<string, string> = { 'Connection': 'close' };
    let sessionA: rcp.Session | undefined = undefined;
    let sessionB: rcp.Session | undefined = undefined;
    try {
      let started = Date.now();
      const p1 = await httpGetProbe(connStatsUrl, caPemA, undefined, emptyHeaders);
      this.recordStep(steps, 1, 'http CA_A（无 Pin）', '200', p1.outcome,
        describeProbeOutcome(p1) + `，tcpConnections ${parseTcpConnections(p1.body)}`,
        Date.now() - started);

      started = Date.now();
      const p2 = await httpGetProbe(connStatsUrl, caPemB, undefined, emptyHeaders);
      let step2Detail = describeProbeOutcome(p2);
      if (p2.outcome === '200-ok') {
        step2Detail += `，tcpConnections ${parseTcpConnections(p2.body)}`;
      }
      this.recordStep(steps, 2, 'http CA_B 默认 keep-alive（无 Pin）', '200 或 TLS error（记录）',
        p2.outcome, step2Detail, Date.now() - started);

      started = Date.now();
      const p3 = await httpGetProbe(connStatsUrl, caPemB, undefined, closeHeaders);
      this.recordStep(steps, 3, 'http CA_B + Connection: close（无 Pin）', '200 或 TLS error（记录）',
        p3.outcome, describeProbeOutcome(p3), Date.now() - started);

      started = Date.now();
      const p4 = await httpGetProbe(connStatsUrl, caPemA, input.pinB, emptyHeaders);
      this.recordStep(steps, 4, 'http CA_A + 错误 Pin_B', 'TLS error', p4.outcome,
        describeProbeOutcome(p4), Date.now() - started);

      started = Date.now();
      sessionA = createRcpSession(caPemA, input.pinA);
      let firstTcp = -1;
      let lastTcp = -1;
      let step5Outcome = '未执行';
      let step5Detail = '';
      for (let i = 1; i <= 3; i++) {
        const r = await rcpSessionGet(sessionA, connStatsUrl);
        if (r.outcome !== '200-ok') {
          step5Outcome = r.outcome;
          step5Detail = describeProbeOutcome(r);
          break;
        }
        const tcp = parseTcpConnections(r.body);
        if (i === 1) {
          firstTcp = tcp;
        }
        lastTcp = tcp;
        step5Outcome = r.outcome;
        step5Detail = `tcpConnections ${firstTcp} -> ${lastTcp}（delta ${lastTcp - firstTcp}）`;
      }
      this.recordStep(steps, 5, 'rcp 单会话 CA_A+Pin_A ×3', '200，记录 tcpConnections 增量',
        step5Outcome, step5Detail, Date.now() - started);

      started = Date.now();
      sessionB = createRcpSession(caPemB, input.pinB);
      const r6 = await rcpSessionGet(sessionB, connStatsUrl);
      this.recordStep(steps, 6, 'rcp 新会话 CA_B+Pin_B（A 保持打开）', 'TLS error', r6.outcome,
        describeProbeOutcome(r6), Date.now() - started);

      started = Date.now();
      if (sessionA !== undefined) {
        sessionA.close();
        sessionA = undefined;
      }
      const r7 = await rcpSessionGet(sessionB, connStatsUrl);
      this.recordStep(steps, 7, 'rcp 关闭 A 后 CA_B+Pin_B', 'TLS error', r7.outcome,
        describeProbeOutcome(r7), Date.now() - started);

      started = Date.now();
      let wssDetail = '';
      try {
        const wssA = await testM0ControlWebSocket(input.address, input.port, input.caDerA, context.filesDir);
        const wssB = await testM0ControlWebSocket(input.address, input.port, input.caDerB, context.filesDir);
        wssDetail = `CA_A：${wssA}；CA_B：${wssB}`;
      } catch (error) {
        wssDetail = 'WSS 测试异常：' + errorText(error as BusinessError);
      }
      this.recordStep(steps, 8, 'wss CA_A 后 CA_B', '记录两次结果', 'done', wssDetail,
        Date.now() - started);

      const report: TrustMatrixReport = {
        startedAtMs: reportStartedAtMs,
        finishedAtMs: Date.now(),
        baseUrl: input.baseUrl,
        steps: steps
      };
      try {
        writeTextFile(context.filesDir + '/p1-trust-matrix.json', JSON.stringify(report));
        this.matrixStatus = '信任矩阵完成，报告已写入 p1-trust-matrix.json。';
      } catch (_) {
        this.matrixStatus = '信任矩阵完成，但报告写入失败。';
      }
    } finally {
      if (sessionA !== undefined) {
        sessionA.close();
      }
      if (sessionB !== undefined) {
        sessionB.close();
      }
      this.isRunningMatrix = false;
    }
  }

  build() {
    Column({ space: 20 }) {
      Column({ space: 12 }) {
        Text('预研一：原生录屏 H.264 硬编与后台保活')
          .fontSize(16)
          .fontWeight(FontWeight.Bold)
        Button('探测编码器与 TSVC')
          .id('p1-probe-encoder')
          .width('100%')
          .attributeModifier(pillGlass(!this.isSpiking ? 'secondary' : 'disabled'))
          .fontColor(!this.isSpiking ? $r('app.color.btn_secondary_text') : $r('app.color.btn_disabled_text'))
          .enabled(!this.isSpiking)
          .onClick(() => {
            this.probeEncoders();
          })
        if (this.encoderProbe.length > 0) {
          Text(this.encoderProbe)
            .id('p1-encoder-probe')
            .fontSize(13)
            .fontColor('#465367')
        }
        Row() {
          Text('开启 audioRecording 长时任务')
            .fontSize(15)
          Blank()
          Toggle({ type: ToggleType.Switch, isOn: this.keepAudioTask })
            .id('p1-audio-task-toggle')
            .onChange((value: boolean) => {
              this.keepAudioTask = value;
            })
        }
        .width('100%')
        Button('开始录屏硬编预研')
          .id('p1-start-spike')
          .width('100%')
          .attributeModifier(pillGlass(!this.isSpiking ? 'primary' : 'disabled'))
          .fontColor(!this.isSpiking ? '#FFFFFF' : $r('app.color.btn_disabled_text'))
          .enabled(!this.isSpiking)
          .onClick(() => {
            this.startScreenSpikeProbe();
          })
        Button('停止录屏并落盘报告')
          .id('p1-stop-spike')
          .width('100%')
          .attributeModifier(pillGlass(this.isSpiking ? 'secondary' : 'disabled'))
          .fontColor(this.isSpiking ? $r('app.color.btn_secondary_text') : $r('app.color.btn_disabled_text'))
          .enabled(this.isSpiking)
          .onClick(() => {
            this.stopScreenSpikeProbe();
          })
        if (this.spikeStats.length > 0) {
          Text(this.spikeStats)
            .id('p1-spike-stats')
            .fontSize(13)
            .fontColor('#465367')
        }
        if (this.spikeStatus.length > 0) {
          Text(this.spikeStatus)
            .id('p1-spike-status')
            .fontSize(14)
        }
      }
      .width('100%')
      .padding(16)
      .borderRadius(12)
      .backgroundColor('#FFFFFF')
      .alignItems(HorizontalAlign.Start)

      Column({ space: 12 }) {
        Text('预研二：dataTransfer 长时任务与进度通知')
          .fontSize(16)
          .fontWeight(FontWeight.Bold)
        Button('测试通知授权与 15s 后台任务')
          .id('p1-bg-datatransfer')
          .width('100%')
          .attributeModifier(pillGlass(!this.isTestingBg ? 'secondary' : 'disabled'))
          .fontColor(!this.isTestingBg ? $r('app.color.btn_secondary_text') : $r('app.color.btn_disabled_text'))
          .enabled(!this.isTestingBg)
          .onClick(() => {
            this.runDataTransferProbe();
          })
        if (this.bgStatus.length > 0) {
          Text(this.bgStatus)
            .id('p1-bg-status')
            .fontSize(14)
        }
      }
      .width('100%')
      .padding(16)
      .borderRadius(12)
      .backgroundColor('#FFFFFF')
      .alignItems(HorizontalAlign.Start)

      Column({ space: 12 }) {
        Text('预研三：G1 信任上下文复用矩阵 E9')
          .fontSize(16)
          .fontWeight(FontWeight.Bold)
        Text('需先在应用沙箱放置 p1-matrix-input.json（baseUrl、address、port、caDerA、pinA、caDerB、pinB）。')
          .fontSize(13)
          .fontColor('#465367')
        Button('运行 8 步信任隔离矩阵')
          .id('p1-trust-matrix')
          .width('100%')
          .attributeModifier(pillGlass(!this.isRunningMatrix ? 'secondary' : 'disabled'))
          .fontColor(!this.isRunningMatrix ? $r('app.color.btn_secondary_text') : $r('app.color.btn_disabled_text'))
          .enabled(!this.isRunningMatrix)
          .onClick(() => {
            this.runTrustMatrix();
          })
        if (this.matrixStatus.length > 0) {
          Text(this.matrixStatus)
            .id('p1-matrix-status')
            .fontSize(14)
        }
        ForEach(this.matrixLines, (line: string, index: number) => {
          Text(line)
            .fontSize(13)
            .fontColor('#465367')
        }, (line: string, index: number) => `${index}-${line}`)
      }
      .width('100%')
      .padding(16)
      .borderRadius(12)
      .backgroundColor('#FFFFFF')
      .alignItems(HorizontalAlign.Start)
    }
    .width('100%')
    .alignItems(HorizontalAlign.Start)
  }
}
