/**
 * @file 独立扫码配对视图与统一模板的手机屏幕共享视图。
 */
import { BusinessError } from '@kit.BasicServicesKit';
import { http } from '@kit.NetworkKit';
import { scanBarcode, scanCore } from '@kit.ScanKit';
import { ScreenShareStatus } from '../model/FrontendModels';
import { TargetComputerHeaderCard } from './TabsAndDetailViews';
import { pillGlass } from './ImmersiveGlass';
import { canSavePairing, savePairing, setPairingFilesDir } from '../pairing/PairingAsset';
import { PairingInvitation, parsePairedDeviceResponse, parsePairingCode } from '../pairing/PairingCode';
import {
  PairedResponse,
  parseQrRedemptionPending,
  pollQrRedemption,
  QrRedemptionPollPayload,
  redeemPairingWithKey
} from '../pairing/PairingConnection';
import {
  loadOrCreateClientInstanceId,
  PairedComputerRecord,
  upsertPairedComputerRecord
} from '../discovery/DeviceSettingsStore';
import { fetchDiscoverInfo, localPhoneDisplayName } from '../discovery/PairRequestClient';
import { controlChannelManager } from '../discovery/ControlChannelManager';
import {
  ScreenResolutionPreset,
  ScreenSessionPhase,
  ScreenSessionUiState,
  ScreenShareSessionManager,
  ScreenStateListener
} from '../media/ScreenShareSession';

interface QrApprovedPayload {
  deviceId: string;
  credential: string;
}

function shareStatusLabel(s: ScreenShareStatus): string {
  if (s === 'awaitingConsent') {
    return '等待系统授权';
  }
  if (s === 'connecting') {
    return '正在连接电脑';
  }
  if (s === 'streaming') {
    return '共享进行中';
  }
  if (s === 'stopping') {
    return '正在停止';
  }
  if (s === 'failed') {
    return '共享失败';
  }
  if (s === 'stopped') {
    return '共享已结束';
  }
  return '准备就绪';
}

function sessionPhaseLabel(phase: ScreenSessionPhase): string {
  if (phase === 'awaitingConsent') {
    return '等待系统授权';
  }
  if (phase === 'connecting') {
    return '连接中';
  }
  if (phase === 'streaming') {
    return '共享中';
  }
  if (phase === 'stopping') {
    return '正在停止';
  }
  if (phase === 'failed') {
    return '共享失败';
  }
  if (phase === 'stopped') {
    return '已结束';
  }
  return '未开始';
}

function degradationLabel(level: number): string {
  if (level >= 3) {
    return 'L3 重度';
  }
  if (level === 2) {
    return 'L2 中度';
  }
  if (level === 1) {
    return 'L1 轻度';
  }
  return 'L0 正常';
}

function tsvcLabel(active: boolean): string {
  return active ? '已启用' : '未启用';
}

function privacyMaskLabel(masked: boolean): string {
  return masked ? '隐私窗口已遮罩' : '未遮罩';
}

/**
 * 独立纯粹的扫码配对专页（仅由「设备」页或未配对引导触发，不再混入文件发送/接收面板）。
 */
@Component
export struct QrPairView {
  @Prop hasPairing: boolean = false;
  @Prop currentComputerName: string = '';
  onPairedSuccess: () => void = () => {};

  @State private isScanning: boolean = false;
  @State private isPairing: boolean = false;
  @State private preview: PairingInvitation | undefined = undefined;
  @State private scanStatus: string = '';
  @State private statusFailed: boolean = false;

  private delayMs(ms: number): Promise<void> {
    return new Promise<void>((resolve) => {
      setTimeout(() => {
        resolve();
      }, ms);
    });
  }

  private async scanPairingCode(): Promise<void> {
    if (this.isScanning || this.isPairing) {
      return;
    }
    this.preview = undefined;
    this.scanStatus = '';
    this.statusFailed = false;
    const context = this.getUIContext().getHostContext();
    if (context === undefined) {
      this.scanStatus = '暂时无法打开系统扫码相机。';
      this.statusFailed = true;
      return;
    }
    this.isScanning = true;
    try {
      const result = await scanBarcode.startScanForResult(context, {
        scanTypes: [scanCore.ScanType.QR_CODE]
      });
      this.preview = parsePairingCode(result.originalValue);
      if (this.preview === undefined) {
        this.scanStatus = '此二维码不是有效的鸿窗互联配对码。';
        this.statusFailed = true;
      }
    } catch (error) {
      this.scanStatus = (error as BusinessError).code === 1000500002
        ? '已取消扫码。'
        : '暂时无法启动相机扫码，请检查扫码服务权限。';
      this.statusFailed = (error as BusinessError).code !== 1000500002;
    } finally {
      this.isScanning = false;
    }
  }

  private async confirmPairing(): Promise<void> {
    const invitation = this.preview;
    if (invitation === undefined || this.isPairing) {
      return;
    }
    if (!canSavePairing(invitation)) {
      this.scanStatus = '配对码中的证书数据超出上限，无法保存。';
      this.statusFailed = true;
      return;
    }

    this.isPairing = true;
    this.statusFailed = false;
    this.scanStatus = '正在向电脑提交安全配对请求…';
    const pairingContext = this.getUIContext().getHostContext();
    let clientId = '';
    if (pairingContext !== undefined) {
      try {
        await setPairingFilesDir(pairingContext.filesDir);
        clientId = await loadOrCreateClientInstanceId(pairingContext);
      } catch (_) {
        clientId = '';
      }
    }

    try {
      const redeemed = await redeemPairingWithKey(invitation, clientId, localPhoneDisplayName(clientId));
      const response = redeemed.response;
      if (response.responseCode === http.ResponseCode.FORBIDDEN) {
        this.scanStatus = '该配对码已过期或被使用，请在电脑端重新生成二维码。';
        this.statusFailed = true;
        return;
      }
      if (response.responseCode === http.ResponseCode.UNAVAILABLE) {
        this.scanStatus = '电脑端暂时无法保存配对，请稍后重试。';
        this.statusFailed = true;
        return;
      }
      let device = response.responseCode === http.ResponseCode.CREATED && typeof response.result === 'string'
        ? parsePairedDeviceResponse(response.result) : undefined;
      if (response.responseCode === 202 && typeof response.result === 'string') {
        const pending = parseQrRedemptionPending(response.result);
        if (pending === undefined) {
          this.scanStatus = '电脑返回了意外的配对响应，请重新扫码。';
          this.statusFailed = true;
          return;
        }
        this.scanStatus = '已扫码提交，请在电脑二维码弹窗点击「允许此设备配对」…';
        const maxIterations = Math.min(75, Math.max(15, pending.expiresInSeconds + 5));
        let approved = false;
        for (let i = 0; i < maxIterations && !approved; i++) {
          await this.delayMs(1000);
          let polled: PairedResponse | undefined = undefined;
          try {
            polled = await pollQrRedemption(invitation, pending.redemptionId, pending.pollToken);
          } catch (_) {
            continue;
          }
          if (polled.responseCode === http.ResponseCode.OK && typeof polled.result === 'string') {
            let statusObj: QrRedemptionPollPayload | null = null;
            try {
              statusObj = JSON.parse(polled.result) as QrRedemptionPollPayload | null;
            } catch (_) {
              statusObj = null;
            }
            if (statusObj !== null) {
              if (statusObj.status === 'approved') {
                device = parsePairedDeviceResponse(polled.result);
                if (device === undefined) {
                  const fallback: QrApprovedPayload = {
                    deviceId: typeof statusObj.deviceId === 'string' && statusObj.deviceId.length > 0
                      ? statusObj.deviceId
                      : pending.deviceId,
                    credential: typeof statusObj.credential === 'string' ? statusObj.credential : ''
                  };
                  device = parsePairedDeviceResponse(JSON.stringify(fallback));
                }
                if (device === undefined) {
                  this.scanStatus = '电脑返回了意外的配对响应，请重新扫码。';
                  this.statusFailed = true;
                  return;
                }
                approved = true;
              } else if (statusObj.status === 'rejected') {
                this.scanStatus = '电脑端已拒绝本次扫码配对。';
                this.statusFailed = true;
                return;
              } else if (statusObj.status === 'expired') {
                this.scanStatus = '等待电脑确认超时，请重新生成配对二维码。';
                this.statusFailed = true;
                return;
              }
            }
          }
        }
        if (!approved) {
          this.scanStatus = '等待电脑确认超时，请重新生成配对二维码。';
          this.statusFailed = true;
          return;
        }
      }
      if (device === undefined) {
        this.scanStatus = '电脑返回了意外的配对响应，请重新扫码。';
        this.statusFailed = true;
        return;
      }

      device.privateKey = redeemed.privateKey;
      try {
        await savePairing(invitation, device);
      } catch (_) {
        this.scanStatus = '手机保存配对凭证失败，请重试。';
        this.statusFailed = true;
        return;
      }

      // 尽力获取电脑真实主机名称与 serverId，避免配对初期仅显示泛化的“Windows 电脑”。
      let resolvedName: string = 'Windows 电脑';
      let resolvedServerId: string = '';
      const portNum: number = Number(invitation.port);
      if (portNum > 0 && portNum <= 65535) {
        try {
          const info = await fetchDiscoverInfo(invitation.address, portNum);
          if (info.deviceName.trim().length > 0) {
            resolvedName = info.deviceName.trim();
          }
          if (info.serverId.trim().length > 0) {
            resolvedServerId = info.serverId.trim();
          }
        } catch (_) {
        }
      }

      if (pairingContext !== undefined) {
        const record: PairedComputerRecord = {
          deviceId: device.deviceId,
          deviceName: resolvedName,
          address: invitation.address,
          port: invitation.port,
          serverId: resolvedServerId,
          caDer: invitation.caDer,
          pin: invitation.pin,
          isDefault: true,
          lastSeenMs: Date.now()
        };
        try {
          await upsertPairedComputerRecord(pairingContext, record);
        } catch (_) {
        }
        controlChannelManager().applyAutoConnectPolicy(pairingContext).catch(() => {});
      }

      this.preview = undefined;
      this.scanStatus = `已成功配对 ${resolvedName}，安全连接正在建立…`;
      this.statusFailed = false;
      this.getUIContext().getPromptAction().showToast({ message: `配对成功：${resolvedName}`, duration: 2200 });
      this.onPairedSuccess();
    } catch (error) {
      this.scanStatus = (error as Error).message || '无法通过 HTTPS 连接该电脑，请确认双端在同一局域网。';
      this.statusFailed = true;
    } finally {
      this.isPairing = false;
    }
  }

  build() {
    Column({ space: 12 }) {
      Column({ space: 10 }) {
        Text('扫描电脑端配对二维码')
          .fontSize(16)
          .fontWeight(FontWeight.Bold)
          .fontColor($r('app.color.text_primary'))
        Text('扫描电脑端「配对二维码」并确认允许连接')
          .fontSize(13)
          .fontColor($r('app.color.text_secondary'))
        if (this.hasPairing && this.currentComputerName.length > 0) {
          Text(`当前默认：${this.currentComputerName}`)
            .fontSize(12)
            .fontColor($r('app.color.text_muted'))
        }

        Button(this.isScanning ? '正在打开相机…' : '打开相机扫描配对码', { type: ButtonType.Capsule })
          .id('qr-pair-scan')
          .width('100%')
          .height(44)
          .attributeModifier(pillGlass((!this.isScanning && !this.isPairing) ? 'primary' : 'disabled'))
          .fontColor((!this.isScanning && !this.isPairing) ? '#FFFFFF' : $r('app.color.btn_disabled_text'))
          .enabled(!this.isScanning && !this.isPairing)
          .onClick(() => { this.scanPairingCode(); })
      }
      .width('100%')
      .padding(18)
      .borderRadius(22)
      .backgroundColor($r('app.color.card_bg'))
      .border({ width: 0.8, color: $r('app.color.card_border') })
      .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
      .alignItems(HorizontalAlign.Start)

      if (this.preview !== undefined) {
        Column({ space: 10 }) {
          Text('发现待确认配对的电脑')
            .fontSize(15)
            .fontWeight(FontWeight.Bold)
            .fontColor($r('app.color.text_primary'))
          Text(`局域网端点：${this.preview.address}:${this.preview.port}`)
            .fontSize(13)
            .fontColor($r('app.color.text_secondary'))
          Text('安全校验：已绑定 TLS 1.3 证书与公钥指纹')
            .fontSize(12)
            .fontColor($r('app.color.status_success_fg'))

          Row({ space: 10 }) {
            Button(this.isPairing ? '正在配对…' : (this.hasPairing ? '确认添加并设为默认' : '确认配对'), { type: ButtonType.Capsule })
              .id('qr-pair-confirm')
              .layoutWeight(1)
              .height(42)
              .attributeModifier(pillGlass(!this.isPairing ? 'primary' : 'disabled'))
              .fontColor('#FFFFFF')
              .enabled(!this.isPairing)
              .onClick(() => { this.confirmPairing(); })
            Button('取消', { type: ButtonType.Capsule })
              .layoutWeight(1)
              .height(42)
              .attributeModifier(pillGlass(!this.isPairing ? 'secondary' : 'disabled'))
              .fontColor($r('app.color.btn_secondary_text'))
              .enabled(!this.isPairing)
              .onClick(() => { this.preview = undefined; })
          }
          .width('100%')
        }
        .width('100%')
        .padding(16)
        .borderRadius(12)
        .backgroundColor($r('app.color.card_bg'))
        .alignItems(HorizontalAlign.Start)
      }

      if (this.scanStatus.length > 0) {
        Column() {
          Text(this.scanStatus)
            .id('qr-pair-scan-status')
            .fontSize(13)
            .fontColor(this.statusFailed ? $r('app.color.status_danger_fg') : $r('app.color.text_primary'))
        }
        .width('100%')
        .padding(14)
        .borderRadius(12)
        .backgroundColor(this.statusFailed ? $r('app.color.status_danger_bg') : $r('app.color.card_bg'))
        .alignItems(HorizontalAlign.Start)
      }
    }
    .width('100%')
    .padding(16)
    .alignItems(HorizontalAlign.Start)
  }
}

/**
 * 子页面 4：共享手机屏幕（统一三段式模板：目标电脑头部 -> 首屏投屏发起/停止卡片 -> 参数/指标/秒表）。
 */
@Component
export struct ScreenShareView {
  @Prop hasPairing: boolean = false;
  @Prop targetComputerName: string = '';
  @Prop isTargetOnline: boolean = false;
  @Prop needsRepairing: boolean = false;
  @Prop shareStatus: ScreenShareStatus = 'idle';
  @Prop shareReason: string = '';
  @State private sessionState: ScreenSessionUiState = {
    phase: 'idle',
    statusText: '',
    resolutionText: '',
    fps: 30,
    tsvcActive: false,
    degradationLevel: 0,
    inFlightFrames: 0,
    encodedFrames: 0,
    sentFrames: 0,
    droppedFrames: 0,
    privacyMasked: false,
    ackWindowEnabled: true
  };
  @State private resolutionPreset: ScreenResolutionPreset = '720p';
  @State private ackWindowOn: boolean = true;
  @State private glassTimerPinned: boolean = false;
  @State private glassNowMs: number = 0;
  onGoManageDevices: () => void = () => {};
  onGoQrPair: () => void = () => {};
  onRequestShare: () => void = () => {};
  onStopShare: () => void = () => {};
  private sessionManager: ScreenShareSessionManager = ScreenShareSessionManager.shared();
  private stateListener: ScreenStateListener = (state: ScreenSessionUiState) => {};
  private glassTimerId: number = -1;

  aboutToAppear(): void {
    this.applySessionState(this.sessionManager.getState());
    this.resolutionPreset = this.sessionManager.getResolutionPreset();
    this.stateListener = (state: ScreenSessionUiState) => {
      this.applySessionState(state);
    };
    this.sessionManager.addStateListener(this.stateListener);
    this.refreshGlassTimer();
  }

  aboutToDisappear(): void {
    this.sessionManager.removeStateListener(this.stateListener);
    if (this.glassTimerId >= 0) {
      clearInterval(this.glassTimerId);
      this.glassTimerId = -1;
    }
  }

  private applySessionState(state: ScreenSessionUiState): void {
    this.sessionState = state;
    this.ackWindowOn = state.ackWindowEnabled;
    this.refreshGlassTimer();
  }

  private refreshGlassTimer(): void {
    const shouldRun: boolean = this.glassTimerPinned;
    if (shouldRun && this.glassTimerId < 0) {
      this.glassTimerId = setInterval(() => {
        this.glassNowMs = Date.now() % 100000;
      }, 16);
    } else if (!shouldRun && this.glassTimerId >= 0) {
      clearInterval(this.glassTimerId);
      this.glassTimerId = -1;
    }
  }

  private isSharing(): boolean {
    const phase: ScreenSessionPhase = this.sessionState.phase;
    return phase === 'awaitingConsent' || phase === 'connecting' || phase === 'streaming';
  }

  private presetSwitchable(): boolean {
    const phase: ScreenSessionPhase = this.sessionState.phase;
    return phase === 'idle' || phase === 'stopped' || phase === 'failed';
  }

  private selectPreset(preset: ScreenResolutionPreset): void {
    if (!this.presetSwitchable()) {
      return;
    }
    this.resolutionPreset = preset;
    this.sessionManager.setResolutionPreset(preset);
  }

  private setAckWindow(enabled: boolean): void {
    this.ackWindowOn = enabled;
    this.sessionManager.setAckWindowEnabled(enabled);
  }

  private glassNowText(): string {
    let text: string = (this.glassNowMs % 100000).toString();
    while (text.length < 5) {
      text = '0' + text;
    }
    return text;
  }

  build() {
    Column({ space: 12 }) {
      TargetComputerHeaderCard({
        hasPairing: this.hasPairing,
        computerName: this.targetComputerName,
        isOnline: this.isTargetOnline,
        needsRepairing: this.needsRepairing,
        onGoManageDevices: () => this.onGoManageDevices(),
        onGoQrPair: () => this.onGoQrPair()
      })

      Column({ space: 10 }) {
        Row({ space: 8 }) {
          Text('屏幕投射控制')
            .fontSize(16)
            .fontWeight(FontWeight.Bold)
            .fontColor($r('app.color.text_primary'))
            .layoutWeight(1)
          Text(shareStatusLabel(this.shareStatus))
            .fontSize(11)
            .fontColor(this.isSharing() ? $r('app.color.status_success_fg') : $r('app.color.brand_primary'))
            .backgroundColor(this.isSharing() ? $r('app.color.status_success_bg') : $r('app.color.brand_soft_bg'))
            .padding({ left: 10, right: 10, top: 3, bottom: 3 })
            .borderRadius(999)
        }
        .width('100%')

        Text('单向无声投射，每次由系统弹窗授权，结束即刻清屏')
          .fontSize(13)
          .fontColor($r('app.color.text_secondary'))

        if (this.shareReason.length > 0) {
          Text(this.shareReason)
            .fontSize(13)
            .fontColor($r('app.color.brand_primary'))
        }

        if (this.isSharing()) {
          Button('停止屏幕共享', { type: ButtonType.Capsule })
            .id('stop-screen-share')
            .width('100%')
            .height(44)
            .attributeModifier(pillGlass('dangerSolid'))
            .fontColor('#FFFFFF')
            .onClick(() => this.onStopShare())
        } else {
          Button('发起屏幕共享', { type: ButtonType.Capsule })
            .id('request-screen-share')
            .width('100%')
            .height(44)
            .attributeModifier(pillGlass(this.hasPairing ? 'primary' : 'disabled'))
            .fontColor(this.hasPairing ? '#FFFFFF' : $r('app.color.btn_disabled_text'))
            .enabled(this.hasPairing)
            .onClick(() => this.onRequestShare())
        }
      }
      .width('100%')
      .padding(18)
      .borderRadius(22)
      .backgroundColor($r('app.color.card_bg'))
      .border({ width: 0.8, color: $r('app.color.card_border') })
      .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
      .alignItems(HorizontalAlign.Start)

      Column({ space: 12 }) {
        Text('投屏参数')
          .fontSize(16)
          .fontWeight(FontWeight.Bold)
          .fontColor($r('app.color.text_primary'))
        Row({ space: 8 }) {
          Button('720p · 30fps（默认低延迟）')
            .id('screen-preset-720p')
            .layoutWeight(1)
            .fontSize(12)
            .height(38)
            .attributeModifier(pillGlass(this.presetSwitchable()
              ? (this.resolutionPreset === '720p' ? 'primary' : 'secondary')
              : 'disabled'))
            .fontColor(this.resolutionPreset === '720p' ? '#FFFFFF' : $r('app.color.btn_secondary_text'))
            .enabled(this.presetSwitchable())
            .onClick(() => {
              this.selectPreset('720p');
            })
          Button('1080p · 30fps（高清文字）')
            .id('screen-preset-1080p')
            .layoutWeight(1)
            .fontSize(12)
            .height(38)
            .attributeModifier(pillGlass(this.presetSwitchable()
              ? (this.resolutionPreset === '1080p' ? 'primary' : 'secondary')
              : 'disabled'))
            .fontColor(this.resolutionPreset === '1080p' ? '#FFFFFF' : $r('app.color.btn_secondary_text'))
            .enabled(this.presetSwitchable())
            .onClick(() => {
              this.selectPreset('1080p');
            })
        }
        .width('100%')

        Row() {
          Text('接收端 ACK 在途帧控制（防缓冲膨胀）')
            .fontSize(13)
            .fontColor($r('app.color.text_primary'))
            .layoutWeight(1)
          Toggle({ type: ToggleType.Switch, isOn: this.ackWindowOn })
            .id('screen-ack-window-toggle')
            .onChange((value: boolean) => {
              this.setAckWindow(value);
            })
        }
        .width('100%')
        Text('开启后可限制在途未确认帧数，降低弱网下的投屏延迟，调整于下一次会话生效。')
          .fontSize(12)
          .fontColor($r('app.color.text_muted'))
        if (!this.presetSwitchable()) {
          Text('共享进行中，分辨率档位将于下一次会话生效。')
            .fontSize(12)
            .fontColor($r('app.color.text_muted'))
        }
      }
      .width('100%')
      .padding(18)
      .borderRadius(22)
      .backgroundColor($r('app.color.card_bg'))
      .border({ width: 0.8, color: $r('app.color.card_border') })
      .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
      .alignItems(HorizontalAlign.Start)

      Column({ space: 8 }) {
        Text('实时投屏指标')
          .fontSize(16)
          .fontWeight(FontWeight.Bold)
          .fontColor($r('app.color.text_primary'))
        Text('当前状态：' + sessionPhaseLabel(this.sessionState.phase) +
          (this.sessionState.statusText.length > 0 ? '（' + this.sessionState.statusText + '）' : ''))
          .fontSize(13)
          .fontColor($r('app.color.text_secondary'))
        Text('分辨率：' + (this.sessionState.resolutionText.length > 0 ? this.sessionState.resolutionText : '待启动') +
          ' · ' + this.sessionState.fps + ' fps')
          .fontSize(13)
          .fontColor($r('app.color.text_secondary'))
        Text('硬件 TSVC 状态：' + tsvcLabel(this.sessionState.tsvcActive))
          .fontSize(13)
          .fontColor($r('app.color.text_secondary'))
        Text('当前降级等级：' + degradationLabel(this.sessionState.degradationLevel))
          .fontSize(13)
          .fontColor(this.sessionState.degradationLevel > 0 ? $r('app.color.status_warning_fg') : $r('app.color.text_secondary'))
        Text('在途未确认帧数：' + this.sessionState.inFlightFrames)
          .fontSize(13)
          .fontColor($r('app.color.text_secondary'))
        Text('已发帧数 / 丢帧数：' + this.sessionState.sentFrames + ' / ' + this.sessionState.droppedFrames)
          .fontSize(13)
          .fontColor($r('app.color.text_secondary'))
        Text('隐私窗口遮罩：' + privacyMaskLabel(this.sessionState.privacyMasked))
          .fontSize(13)
          .fontColor($r('app.color.text_secondary'))
      }
      .width('100%')
      .padding(18)
      .borderRadius(22)
      .backgroundColor($r('app.color.card_bg'))
      .border({ width: 0.8, color: $r('app.color.card_border') })
      .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
      .alignItems(HorizontalAlign.Start)

      Column({ space: 8 }) {
        Row() {
          Text('毫秒级电子秒表（供 240fps 慢动作玻璃到玻璃测延）')
            .fontSize(13)
            .fontColor($r('app.color.text_primary'))
            .layoutWeight(1)
          Toggle({ type: ToggleType.Switch, isOn: this.glassTimerPinned })
            .id('screen-glass-timer-toggle')
            .onChange((value: boolean) => {
              this.glassTimerPinned = value;
              this.refreshGlassTimer();
            })
        }
        .width('100%')
        if (this.glassTimerPinned) {
          Text(this.glassNowText())
            .fontSize(44)
            .fontWeight(FontWeight.Bold)
            .fontFamily('monospace')
            .fontColor($r('app.color.brand_primary'))
            .width('100%')
            .textAlign(TextAlign.Center)
        }
        Text('无需切去第三方秒表应用，开启后可配合另一台手机慢动作同框拍摄以估算端到端画面延迟。')
          .fontSize(12)
          .fontColor($r('app.color.text_muted'))
      }
      .id('screen-glass-timer')
      .width('100%')
      .padding(18)
      .borderRadius(22)
      .backgroundColor($r('app.color.card_bg'))
      .border({ width: 0.8, color: $r('app.color.card_border') })
      .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
      .alignItems(HorizontalAlign.Start)
    }
    .width('100%')
    .padding(16)
    .alignItems(HorizontalAlign.Start)
  }
}
