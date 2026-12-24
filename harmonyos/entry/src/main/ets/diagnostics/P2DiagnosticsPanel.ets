/**
 * @file P2 诊断面板：提供 HUKS 能力探测、设备密钥等级检查、会话复用开关、
 * E1 双模式连接基准与链路吞吐基准等自检入口，用于验证配对信任链路与
 * 传输协议的一致性表现。
 */
import { http } from '@kit.NetworkKit';
import { fileIo } from '@kit.CoreFileKit';
import { detectDeviceKeyTier, DeviceKeyTier, probeHuksP256Support } from '../pairing/DeviceKeyAuth';
import { loadStoredPairing, StoredPairing } from '../pairing/PairingAsset';
import { PairedResponse, pairedTransferRequest } from '../pairing/PairingConnection';
import { closeAllTrustedSessions, isSessionReuseEnabled, setSessionReuseEnabled } from '../pairing/TrustedDeviceSession';
import { runLinkThroughputBenchmark, ThroughputResult } from './ThroughputBenchmark';
import { runCrossPlatformVectorSelfTest, VectorSelfTestReport } from './ProtocolVectorSelfTest';
import { pillGlass } from '../components/ImmersiveGlass';

interface ConnStatsRaw {
  tcpConnections?: number;
  httpRequests?: number;
}

interface ConnStats {
  tcpConnections: number;
  httpRequests: number;
}

interface SelfInfoRaw {
  deviceId?: string;
  serverId?: string;
  deviceName?: string;
  serverKeyTier?: string;
  clientKeyTier?: string;
}

interface TrustTierReport {
  localKeyTier: DeviceKeyTier;
  registeredClientKeyTier: string;
  serverKeyTier: string;
}

interface ModeBenchResult {
  mode: string;
  requests: number;
  tcpDelta: number;
  httpDelta: number;
  avgMs: number;
  p50Ms: number;
  p95Ms: number;
  minMs: number;
  maxMs: number;
}

interface E1BenchReport {
  requests: number;
  v1: ModeBenchResult;
  v2: ModeBenchResult;
  finishedAtMs: number;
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

function errorText(error: Error): string {
  return error.message.length > 0 ? error.message : '未知错误';
}

function percentile(sortedLatencies: number[], p: number): number {
  const rank = Math.ceil(p * sortedLatencies.length);
  const index = Math.max(0, Math.min(sortedLatencies.length - 1, rank - 1));
  return sortedLatencies[index];
}

/** P2 诊断面板组件：聚合密钥体系自检、连接池策略开关与各基准测试操作。 */
@Component
export struct P2DiagnosticsPanel {
  @State private huksResult: string = '';
  @State private tierResult: string = '';
  @State private isProbingHuks: boolean = false;
  @State private isCheckingTier: boolean = false;
  @State private reuseEnabled: boolean = true;
  @State private e1Status: string = '';
  @State private e1Result: string = '';
  @State private isRunningE1: boolean = false;
  @State private p4Status: string = '';
  @State private p4Result: string = '';
  @State private isRunningP4: boolean = false;
  @State private p5Status: string = '';
  @State private p5Result: string = '';
  @State private isRunningP5: boolean = false;

  aboutToAppear(): void {
    this.reuseEnabled = isSessionReuseEnabled();
  }

  private async runVectorSelfTest(): Promise<void> {
    if (this.isRunningP5) {
      return;
    }
    const context = this.getUIContext().getHostContext();
    if (context === undefined) {
      this.p5Status = '暂时无法运行协议向量自检。';
      return;
    }
    this.isRunningP5 = true;
    try {
      const report: VectorSelfTestReport = await runCrossPlatformVectorSelfTest();
      this.p5Status = '自检完成：' + report.passedChecks + '/' + report.totalChecks + ' 项通过'
        + (report.passed ? '，跨端向量全部一致。' : '，存在不一致项。');
      this.p5Result = report.details.join('\n');
      try {
        writeTextFile(context.filesDir + '/p5-vector-selftest.json', JSON.stringify(report));
      } catch (_) {
      }
    } catch (error) {
      this.p5Status = '协议向量自检失败：' + errorText(error as Error);
    } finally {
      this.isRunningP5 = false;
    }
  }

  private async probeHuksKey(): Promise<void> {
    if (this.isProbingHuks) {
      return;
    }
    const context = this.getUIContext().getHostContext();
    if (context === undefined) {
      this.huksResult = '暂时无法测试 HUKS 签名。';
      return;
    }
    this.isProbingHuks = true;
    try {
      const result = await probeHuksP256Support();
      this.huksResult = result;
      try {
        writeTextFile(context.filesDir + '/p2-huks-probe.json', result);
      } catch (_) {
      }
    } catch (error) {
      this.huksResult = 'HUKS 测试失败：' + errorText(error as Error);
    } finally {
      this.isProbingHuks = false;
    }
  }

  private async checkPeerTrustTier(): Promise<void> {
    if (this.isCheckingTier) {
      return;
    }
    const context = this.getUIContext().getHostContext();
    if (context === undefined) {
      this.tierResult = '暂时无法读取信任根档位。';
      return;
    }
    this.isCheckingTier = true;
    try {
      const pairing = await loadStoredPairing();
      if (pairing === undefined) {
        this.tierResult = '尚未配对电脑。';
        return;
      }
      const response: PairedResponse = await pairedTransferRequest(pairing, http.RequestMethod.GET,
        '/v1/devices/self');
      if (response.responseCode !== http.ResponseCode.OK || typeof response.result !== 'string') {
        this.tierResult = `读取电脑信息失败，HTTP ${response.responseCode}。`;
        return;
      }
      let parsed: SelfInfoRaw | null = null;
      try {
        parsed = JSON.parse(response.result) as SelfInfoRaw | null;
      } catch (_) {
        parsed = null;
      }
      if (parsed === null || typeof parsed.serverKeyTier !== 'string' || typeof parsed.clientKeyTier !== 'string') {
        this.tierResult = '电脑返回的信任根档位格式不正确。';
        return;
      }
      const localTier: DeviceKeyTier = detectDeviceKeyTier(pairing.privateKey);
      const report: TrustTierReport = {
        localKeyTier: localTier,
        registeredClientKeyTier: parsed.clientKeyTier,
        serverKeyTier: parsed.serverKeyTier
      };
      try {
        writeTextFile(context.filesDir + '/p2-trust-tier.json', JSON.stringify(report));
      } catch (_) {
      }
      this.tierResult = `本机密钥：${localTier}；电脑登记：${parsed.clientKeyTier}；电脑信任根：${parsed.serverKeyTier}`;
    } catch (error) {
      this.tierResult = '读取信任根档位失败：' + errorText(error as Error);
    } finally {
      this.isCheckingTier = false;
    }
  }

  private async readStats(pairing: StoredPairing): Promise<ConnStats> {
    const response: PairedResponse = await pairedTransferRequest(pairing, http.RequestMethod.GET,
      '/v1/diagnostics/conn-stats');
    if (response.responseCode !== http.ResponseCode.OK || typeof response.result !== 'string') {
      throw new Error(`conn-stats 返回 HTTP ${response.responseCode}。`);
    }
    let parsed: ConnStatsRaw | null = null;
    try {
      parsed = JSON.parse(response.result) as ConnStatsRaw | null;
    } catch (_) {
      parsed = null;
    }
    if (parsed === null || typeof parsed.tcpConnections !== 'number' || typeof parsed.httpRequests !== 'number') {
      throw new Error('conn-stats 响应格式不正确。');
    }
    return {
      tcpConnections: parsed.tcpConnections,
      httpRequests: parsed.httpRequests
    };
  }

  private async runModeBench(pairing: StoredPairing, mode: string): Promise<ModeBenchResult> {
    closeAllTrustedSessions();
    setSessionReuseEnabled(mode === 'v2');
    const warmUp: PairedResponse = await pairedTransferRequest(pairing, http.RequestMethod.GET,
      '/v1/devices/self');
    if (warmUp.responseCode !== http.ResponseCode.OK) {
      throw new Error(`/v1/devices/self 预热请求返回 HTTP ${warmUp.responseCode}。`);
    }
    const before = await this.readStats(pairing);
    const latencies: number[] = [];
    for (let i = 0; i < 20; i++) {
      const startedAtMs = Date.now();
      const response: PairedResponse = await pairedTransferRequest(pairing, http.RequestMethod.GET,
        '/v1/devices/self');
      if (response.responseCode !== http.ResponseCode.OK) {
        throw new Error(`/v1/devices/self 第 ${i + 1} 次请求返回 HTTP ${response.responseCode}。`);
      }
      latencies.push(Date.now() - startedAtMs);
    }
    const after = await this.readStats(pairing);
    const sorted = latencies.sort((a: number, b: number) => a - b);
    let totalMs = 0;
    for (const ms of latencies) {
      totalMs += ms;
    }
    return {
      mode: mode,
      requests: latencies.length,
      tcpDelta: after.tcpConnections - before.tcpConnections,
      httpDelta: after.httpRequests - before.httpRequests,
      avgMs: totalMs / latencies.length,
      p50Ms: percentile(sorted, 0.5),
      p95Ms: percentile(sorted, 0.95),
      minMs: sorted[0],
      maxMs: sorted[sorted.length - 1]
    };
  }

  private async runE1Bench(): Promise<void> {
    if (this.isRunningE1) {
      return;
    }
    const context = this.getUIContext().getHostContext();
    if (context === undefined) {
      this.e1Status = '暂时无法运行 E1 对照。';
      return;
    }
    let pairing: StoredPairing | undefined = undefined;
    try {
      pairing = await loadStoredPairing();
    } catch (error) {
      this.e1Status = '读取已保存配对失败：' + errorText(error as Error);
      return;
    }
    if (pairing === undefined) {
      this.e1Status = '尚未配对电脑。';
      return;
    }
    this.isRunningE1 = true;
    this.e1Result = '';
    this.e1Status = '正在运行 E1 会话复用对照…';
    try {
      const v1 = await this.runModeBench(pairing, 'v1');
      this.e1Status = 'V1 短连接测量完成，正在测量 V2 会话复用…';
      const v2 = await this.runModeBench(pairing, 'v2');
      const report: E1BenchReport = {
        requests: 20,
        v1: v1,
        v2: v2,
        finishedAtMs: Date.now()
      };
      try {
        writeTextFile(context.filesDir + '/p2-e1-session-reuse.json', JSON.stringify(report));
      } catch (_) {
      }
      this.e1Result = `V1 短连接：平均 ${Math.round(v1.avgMs)}ms，p50 ${v1.p50Ms}ms，p95 ${v1.p95Ms}ms，` +
        `最小 ${v1.minMs}ms，最大 ${v1.maxMs}ms，TCP 增量 ${v1.tcpDelta}，HTTP 增量 ${v1.httpDelta}。\n` +
        `V2 会话复用：平均 ${Math.round(v2.avgMs)}ms，p50 ${v2.p50Ms}ms，p95 ${v2.p95Ms}ms，` +
        `最小 ${v2.minMs}ms，最大 ${v2.maxMs}ms，TCP 增量 ${v2.tcpDelta}，HTTP 增量 ${v2.httpDelta}。`;
      this.e1Status = 'E1 对照完成，报告已写入 p2-e1-session-reuse.json。';
    } catch (error) {
      this.e1Status = 'E1 对照失败：' + errorText(error as Error);
    } finally {
      setSessionReuseEnabled(true);
      this.reuseEnabled = true;
      this.isRunningE1 = false;
    }
  }

  private async runThroughputBench(): Promise<void> {
    if (this.isRunningP4) {
      return;
    }
    const context = this.getUIContext().getHostContext();
    if (context === undefined) {
      this.p4Status = '暂时无法运行吞吐测速。';
      return;
    }
    let pairing: StoredPairing | undefined = undefined;
    try {
      pairing = await loadStoredPairing();
    } catch (error) {
      this.p4Status = '读取已保存配对失败：' + errorText(error as Error);
      return;
    }
    if (pairing === undefined) {
      this.p4Status = '尚未配对电脑。';
      return;
    }
    this.isRunningP4 = true;
    this.p4Result = '';
    this.p4Status = '正在运行 16 MiB 上下行吞吐测速…';
    try {
      const result: ThroughputResult = await runLinkThroughputBenchmark(pairing, 4 * 1024 * 1024, 4);
      try {
        writeTextFile(context.filesDir + '/p4-link-throughput.json', JSON.stringify(result));
      } catch (_) {
      }
      this.p4Result = `上行 ${result.uplinkMbps} MB/s（${result.uplinkMs} ms），` +
        `下行 ${result.downlinkMbps} MB/s（${result.downlinkMs} ms），` +
        `每向 ${result.totalBytesEachWay} 字节。`;
      this.p4Status = '吞吐测速完成，结果已写入 p4-link-throughput.json。';
    } catch (error) {
      this.p4Status = '吞吐测速失败：' + errorText(error as Error);
    } finally {
      this.isRunningP4 = false;
    }
  }

  build() {
    Column({ space: 20 }) {
      Column({ space: 12 }) {
        Text('P2-G2 双端硬件信任根')
          .fontSize(16)
          .fontWeight(FontWeight.Bold)
        Button('测试 HUKS P-256 硬件密钥签名')
          .id('p2-huks-probe')
          .width('100%')
          .attributeModifier(pillGlass(!this.isProbingHuks ? 'primary' : 'disabled'))
          .fontColor(!this.isProbingHuks ? '#FFFFFF' : $r('app.color.btn_disabled_text'))
          .enabled(!this.isProbingHuks)
          .onClick(() => {
            this.probeHuksKey();
          })
        if (this.huksResult.length > 0) {
          Text(this.huksResult)
            .id('p2-huks-result')
            .fontSize(13)
            .fontColor('#465367')
        }
        Button('读取双端信任根档位')
          .id('p2-check-peer-tier')
          .width('100%')
          .attributeModifier(pillGlass(!this.isCheckingTier ? 'secondary' : 'disabled'))
          .fontColor(!this.isCheckingTier ? $r('app.color.btn_secondary_text') : $r('app.color.btn_disabled_text'))
          .enabled(!this.isCheckingTier)
          .onClick(() => {
            this.checkPeerTrustTier();
          })
        if (this.tierResult.length > 0) {
          Text(this.tierResult)
            .id('p2-peer-tier-result')
            .fontSize(13)
            .fontColor('#465367')
        }
      }
      .width('100%')
      .padding(16)
      .borderRadius(12)
      .backgroundColor('#FFFFFF')
      .alignItems(HorizontalAlign.Start)

      Column({ space: 12 }) {
        Text('P2-G1 会话复用对照（实验 E1）')
          .fontSize(16)
          .fontWeight(FontWeight.Bold)
        Row() {
          Text(this.reuseEnabled ? '当前模式：V2 会话复用' : '当前模式：V1 短连接')
            .fontSize(15)
          Blank()
          Toggle({ type: ToggleType.Switch, isOn: this.reuseEnabled })
            .id('p2-reuse-toggle')
            .enabled(!this.isRunningE1)
            .onChange((value: boolean) => {
              this.reuseEnabled = value;
              setSessionReuseEnabled(value);
            })
        }
        .width('100%')
        Button('运行 E1：20×V1 vs 20×V2')
          .id('p2-run-e1-bench')
          .width('100%')
          .attributeModifier(pillGlass(!this.isRunningE1 ? 'primary' : 'disabled'))
          .fontColor(!this.isRunningE1 ? '#FFFFFF' : $r('app.color.btn_disabled_text'))
          .enabled(!this.isRunningE1)
          .onClick(() => {
            this.runE1Bench();
          })
        if (this.e1Status.length > 0) {
          Text(this.e1Status)
            .fontSize(14)
        }
        if (this.e1Result.length > 0) {
          Text(this.e1Result)
            .id('p2-e1-result')
            .fontSize(13)
            .fontColor('#465367')
        }
      }
      .width('100%')
      .padding(16)
      .borderRadius(12)
      .backgroundColor('#FFFFFF')
      .alignItems(HorizontalAlign.Start)

      Column({ space: 12 }) {
        Text('链路内存吞吐上限基线（零磁盘 I/O）')
          .fontSize(16)
          .fontWeight(FontWeight.Bold)
        Button('运行 16 MiB 上下行吞吐测速')
          .id('p4-run-throughput')
          .width('100%')
          .attributeModifier(pillGlass(!this.isRunningP4 ? 'primary' : 'disabled'))
          .fontColor(!this.isRunningP4 ? '#FFFFFF' : $r('app.color.btn_disabled_text'))
          .enabled(!this.isRunningP4)
          .onClick(() => {
            this.runThroughputBench();
          })
        if (this.p4Status.length > 0) {
          Text(this.p4Status)
            .fontSize(14)
        }
        if (this.p4Result.length > 0) {
          Text(this.p4Result)
            .id('p4-throughput-result')
            .fontSize(13)
            .fontColor('#465367')
        }
      }
      .width('100%')
      .padding(16)
      .borderRadius(12)
      .backgroundColor('#FFFFFF')
      .alignItems(HorizontalAlign.Start)

      Column({ space: 12 }) {
        Text('跨端共享协议测试向量自检')
          .fontSize(16)
          .fontWeight(FontWeight.Bold)
        Button('运行协议向量自检')
          .id('p5-run-vector-selftest')
          .width('100%')
          .attributeModifier(pillGlass(!this.isRunningP5 ? 'primary' : 'disabled'))
          .fontColor(!this.isRunningP5 ? '#FFFFFF' : $r('app.color.btn_disabled_text'))
          .enabled(!this.isRunningP5)
          .onClick(() => {
            this.runVectorSelfTest();
          })
        if (this.p5Status.length > 0) {
          Text(this.p5Status)
            .fontSize(14)
        }
        if (this.p5Result.length > 0) {
          Text(this.p5Result)
            .id('p5-vector-selftest-result')
            .fontSize(13)
            .fontColor('#465367')
        }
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
