/**
 * @file M0/M1/P1/P2/P5 开发者实验与连通性诊断总视图。
 */
import { BusinessError } from '@kit.BasicServicesKit';
import { http } from '@kit.NetworkKit';
import { scanBarcode, scanCore } from '@kit.ScanKit';
import { canSavePairing, loadPairingSummary, SavedPairingSummary, savePairing, setPairingFilesDir } from '../pairing/PairingAsset';
import { isWindowsEndpoint, PairingInvitation, PairingPreview, parsePairingCode,
  parsePairedDeviceResponse } from '../pairing/PairingCode';
import { applyHttpsTrust, lanRequestOptions, PairedResponse, parseQrRedemptionPending, pollQrRedemption,
  QrRedemptionPollPayload, redeemPairingWithKey, windowsConnectionMessage } from '../pairing/PairingConnection';
import { testM0ControlWebSocket } from '../pairing/M0WebSocketProbe';
import {
  loadOrCreateClientInstanceId,
  PairedComputerRecord,
  upsertPairedComputerRecord
} from '../discovery/DeviceSettingsStore';
import { localPhoneDisplayName } from '../discovery/PairRequestClient';
import { controlChannelManager } from '../discovery/ControlChannelManager';
import { UploadPanel } from '../upload/UploadPanel';
import { DownloadPanel } from '../download/DownloadPanel';
import { P1SpikePanel } from './P1SpikePanel';
import { P2DiagnosticsPanel } from './P2DiagnosticsPanel';
import { pillGlass } from '../components/ImmersiveGlass';

interface HealthResponse {
  status: string;
}

interface QrApprovedDevicePayload {
  deviceId: string;
  credential: string;
}

@Component
export struct DiagnosticsView {
  @Prop pairingOnly: boolean = false;
  @State private address: string = '';
  @State private port: string = '8080';
  @State private useHttps: boolean = false;
  @State private ca: string = '';
  @State private pin: string = '';
  @State private status: string = '';
  @State private isChecking: boolean = false;
  @State private isScanning: boolean = false;
  @State private isPairing: boolean = false;
  @State private isUploading: boolean = false;
  @State private isDownloading: boolean = false;
  @State private preview: PairingInvitation | undefined = undefined;
  @State private savedPairing: SavedPairingSummary | undefined = undefined;
  @State private scanStatus: string = '';
  @State private wssStatus: string = '';
  @State private isCheckingWss: boolean = false;
  @State private isDebug: boolean = false;

  async aboutToAppear(): Promise<void> {
    try {
      const context = this.getUIContext().getHostContext();
      this.isDebug = context !== undefined && context.applicationInfo.debug === true;
    } catch (_) {
      this.isDebug = false;
    }
    try {
      const stored = await loadPairingSummary();
      if (this.savedPairing === undefined) {
        this.savedPairing = stored;
      }
    } catch (_) {
      if (this.scanStatus.length === 0) {
        this.scanStatus = '暂时无法读取已保存的配对。';
      }
    }
  }

  private healthUrl(): string | undefined {
    const address = this.address.trim();
    const port = this.port.trim();
    if (!isWindowsEndpoint(address, port)) {
      return undefined;
    }
    return `${this.useHttps ? 'https' : 'http'}://${address}:${port}/v1/health`;
  }

  private async scanPairingCode(): Promise<void> {
    if (this.isScanning || this.isUploading || this.isDownloading) {
      return;
    }
    this.preview = undefined;
    this.scanStatus = '';
    const context = this.getUIContext().getHostContext();
    if (context === undefined) {
      this.scanStatus = '暂时无法打开扫码界面。';
      return;
    }
    this.isScanning = true;
    try {
      const result = await scanBarcode.startScanForResult(context, {
        scanTypes: [scanCore.ScanType.QR_CODE]
      });
      this.preview = parsePairingCode(result.originalValue);
      if (this.preview === undefined) {
        this.scanStatus = '此二维码无法用于连接 Windows。';
      }
    } catch (error) {
      this.scanStatus = (error as BusinessError).code === 1000500002
        ? '已取消扫码。' : '暂时无法扫码，请检查系统扫码功能。';
    } finally {
      this.isScanning = false;
    }
  }

  private usePairingPreview(): void {
    const preview = this.preview;
    if (preview === undefined) {
      return;
    }
    this.fillConnection(preview);
    this.preview = undefined;
    this.scanStatus = '已填写连接信息。确认地址后，点「测试连接」验证。';
  }

  private fillConnection(target: PairingPreview): void {
    this.address = target.address;
    this.port = target.port;
    this.useHttps = true;
    this.ca = target.caDer;
    this.pin = target.pin;
    this.status = '';
  }

  private delayMs(ms: number): Promise<void> {
    return new Promise<void>((resolve) => {
      setTimeout(() => {
        resolve();
      }, ms);
    });
  }

  private async confirmPairing(): Promise<void> {
    const invitation = this.preview;
    if (invitation === undefined || this.isPairing || this.isChecking || this.isUploading || this.isDownloading) {
      return;
    }
    if (!canSavePairing(invitation)) {
      this.scanStatus = '此配对码的证书信息过大，无法保存。';
      return;
    }

    this.isPairing = true;
    this.preview = undefined;
    this.scanStatus = '正在配对…';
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
        this.scanStatus = '配对码已失效，请在 Windows 上生成新码。';
        return;
      }
      if (response.responseCode === http.ResponseCode.UNAVAILABLE) {
        this.preview = invitation;
        this.scanStatus = 'Windows 暂时无法保存配对，请重试。';
        return;
      }
      let device = response.responseCode === http.ResponseCode.CREATED && typeof response.result === 'string'
        ? parsePairedDeviceResponse(response.result) : undefined;
      if (response.responseCode === 202 && typeof response.result === 'string') {
        const pending = parseQrRedemptionPending(response.result);
        if (pending === undefined) {
          this.scanStatus = 'Windows 返回了意外的配对响应，请重新扫码。';
          return;
        }
        this.scanStatus = '已扫码提交，请在 Windows 二维码窗口点击「允许此设备配对」…';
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
                  const fallback: QrApprovedDevicePayload = {
                    deviceId: typeof statusObj.deviceId === 'string' && statusObj.deviceId.length > 0 ?
                      statusObj.deviceId : pending.deviceId,
                    credential: typeof statusObj.credential === 'string' ? statusObj.credential : ''
                  };
                  device = parsePairedDeviceResponse(JSON.stringify(fallback));
                }
                if (device === undefined) {
                  this.scanStatus = 'Windows 返回了意外的配对响应，请重新扫码。';
                  return;
                }
                approved = true;
              } else if (statusObj.status === 'rejected') {
                this.scanStatus = 'Windows 已拒绝本次扫码配对。';
                return;
              } else if (statusObj.status === 'expired') {
                this.scanStatus = 'Windows 确认超时，请重新生成配对码。';
                return;
              }
            }
          }
        }
        if (!approved) {
          this.scanStatus = '等待 Windows 确认超时，请重新生成配对码。';
          return;
        }
      }
      if (device === undefined) {
        this.scanStatus = 'Windows 返回了意外的配对响应，请重新扫码。';
        return;
      }
      device.privateKey = redeemed.privateKey;
      try {
        await savePairing(invitation, device);
      } catch (_) {
        this.scanStatus = '手机未能保存配对。请在 Windows 停止接收并重新生成配对码。';
        return;
      }
      const context = this.getUIContext().getHostContext();
      if (context !== undefined) {
        const record: PairedComputerRecord = {
          deviceId: device.deviceId,
          deviceName: 'Windows 电脑',
          address: invitation.address,
          port: invitation.port,
          serverId: '',
          caDer: invitation.caDer,
          pin: invitation.pin,
          isDefault: true,
          lastSeenMs: Date.now()
        };
        try {
          await upsertPairedComputerRecord(context, record);
        } catch (_) {
          // 多设备表写入失败不阻断配对结果，仍继续建立控制连接。
        }
        controlChannelManager().applyAutoConnectPolicy(context).catch(() => {});
      }
      this.savedPairing = {
        address: invitation.address, port: invitation.port, caDer: invitation.caDer,
        pin: invitation.pin, deviceId: device.deviceId
      };
      this.fillConnection(invitation);
      this.scanStatus = '配对成功，设备凭证已保存。';
    } catch (error) {
      this.scanStatus = (error as Error).message || '无法通过 HTTPS 配对，请核对连接信息。';
    } finally {
      this.isPairing = false;
    }
  }

  private async checkHealth(): Promise<void> {
    if (this.isChecking) {
      return;
    }
    const url = this.healthUrl();
    if (url === undefined) {
      this.status = '请输入有效的 IPv4 地址和 1 至 65535 之间的端口。';
      return;
    }

    const options = lanRequestOptions(http.RequestMethod.GET);
    if (this.useHttps) {
      const ca = this.ca.replace(/\s/g, '');
      const pin = this.pin.trim();
      if (ca.length % 4 !== 0 || !/^[A-Za-z0-9+/]+={0,2}$/.test(ca) || !/^[A-Za-z0-9+/]{43}=$/.test(pin)) {
        this.status = '请填写 Windows 探针输出的 Base64 CA 和公钥 PIN。';
        return;
      }
      applyHttpsTrust(options, ca, pin);
    }

    this.isChecking = true;
    this.status = '正在连接 Windows…';
    const request = http.createHttp();
    let response: http.HttpResponse;
    try {
      response = await request.request(url, options);
    } catch (error) {
      this.status = windowsConnectionMessage((error as BusinessError).code, this.useHttps);
      return;
    } finally {
      request.destroy();
      this.isChecking = false;
    }

    if (response.responseCode !== http.ResponseCode.OK) {
      this.status = `服务返回 HTTP ${response.responseCode}。`;
      return;
    }
    this.status = '已收到响应，但健康状态无效。';
    if (typeof response.result === 'string') {
      try {
        const body = JSON.parse(response.result) as HealthResponse | null;
        if (body !== null && body.status === 'ok') {
          this.status = this.useHttps ? 'HTTPS 连接成功，Windows 探针正常。' : '连接成功，Windows 探针正常。';
        }
      } catch (_) {
        // Keep the invalid response status for malformed JSON.
      }
    }
  }

  private async checkM0ControlWebSocket(): Promise<void> {
    if (this.isCheckingWss) {
      return;
    }
    if (!isWindowsEndpoint(this.address.trim(), this.port.trim())) {
      this.wssStatus = '请输入有效的 IPv4 地址和端口。';
      return;
    }

    const context = this.getUIContext().getHostContext();
    if (context === undefined) {
      this.wssStatus = '暂时无法打开 WSS 测试。';
      return;
    }

    this.isCheckingWss = true;
    this.wssStatus = '正在测试 WSS 控制通道…';
    try {
      this.wssStatus = await testM0ControlWebSocket(
        this.address.trim(),
        this.port.trim(),
        this.ca,
        context.filesDir);
    } catch (_) {
      this.wssStatus = 'WSS 测试失败，请核对测试 CA 和网络。';
    } finally {
      this.isCheckingWss = false;
    }
  }

  build() {
    Scroll() {
      Column({ space: 20 }) {
        Text(this.pairingOnly ? '配对与文件互传' : '连接 Windows')
          .fontSize(28)
          .fontWeight(FontWeight.Bold)
        if (!this.pairingOnly) {
          Text('在同一测试 Wi-Fi 上启动 Windows 探针，然后扫描配对码或填写地址。')
            .fontSize(16)
            .fontColor('#465367')
        }
        Button('扫描配对码')
          .id('pairing-scan')
          .width('100%')
          .attributeModifier(pillGlass(
            (!this.isScanning && !this.isChecking && !this.isPairing && !this.isUploading && !this.isDownloading)
              ? 'primary' : 'disabled'))
          .fontColor(
            (!this.isScanning && !this.isChecking && !this.isPairing && !this.isUploading && !this.isDownloading)
              ? '#FFFFFF' : $r('app.color.btn_disabled_text'))
          .enabled(!this.isScanning && !this.isChecking && !this.isPairing && !this.isUploading && !this.isDownloading)
          .onClick(() => { this.scanPairingCode(); })
        if (this.preview !== undefined) {
          Text(`Windows ${this.preview.address}:${this.preview.port}`)
            .fontWeight(FontWeight.Medium)
          if (!this.pairingOnly) {
            Text(`公钥 PIN ${this.preview.pin}`)
              .fontSize(14)
          } else {
            Text('安全校验：已绑定 TLS 1.3 证书与公钥指纹')
              .fontSize(14)
          }
          Button(this.savedPairing !== undefined ? '确认更换配对' : '确认配对')
            .id('pairing-confirm')
            .width('100%')
            .attributeModifier(pillGlass(
              (!this.isChecking && !this.isPairing && !this.isUploading && !this.isDownloading)
                ? 'primary' : 'disabled'))
            .fontColor(
              (!this.isChecking && !this.isPairing && !this.isUploading && !this.isDownloading)
                ? '#FFFFFF' : $r('app.color.btn_disabled_text'))
            .enabled(!this.isChecking && !this.isPairing && !this.isUploading && !this.isDownloading)
            .onClick(() => { this.confirmPairing(); })
          Row({ space: 12 }) {
            if (!this.pairingOnly) {
              Button('用于连接测试')
                .attributeModifier(pillGlass(!this.isChecking ? 'secondary' : 'disabled'))
                .fontColor(!this.isChecking ? $r('app.color.btn_secondary_text') : $r('app.color.btn_disabled_text'))
                .enabled(!this.isChecking)
                .onClick(() => { this.usePairingPreview(); })
            }
            Button('取消')
              .attributeModifier(pillGlass(!this.isPairing ? 'secondary' : 'disabled'))
              .fontColor(!this.isPairing ? $r('app.color.btn_secondary_text') : $r('app.color.btn_disabled_text'))
              .enabled(!this.isPairing)
              .onClick(() => { this.preview = undefined; })
          }
        }
        if (this.scanStatus.length > 0) {
          Text(this.scanStatus)
            .id('pairing-scan-status')
            .fontSize(16)
        }
        if (this.savedPairing !== undefined) {
          Text(`已配对 Windows ${this.savedPairing.address}:${this.savedPairing.port}`)
            .id('pairing-saved')
            .fontWeight(FontWeight.Medium)
          if (!this.pairingOnly) {
            Text(`设备 ID ${this.savedPairing.deviceId}`)
              .fontSize(14)
              .fontColor('#465367')
          }
          Column({ space: 10 }) {
            Text('发送文件到电脑（鸿蒙 → Windows）')
              .fontSize(15)
              .fontWeight(FontWeight.Medium)
              .fontColor($r('app.color.text_primary'))
            UploadPanel({ deviceId: this.savedPairing.deviceId, pairingBusy: this.isPairing || this.isDownloading,
              working: this.isUploading })
          }
          .width('100%')
          .padding(16)
          .borderRadius(12)
          .backgroundColor($r('app.color.card_bg'))
          .alignItems(HorizontalAlign.Start)

          Column({ space: 10 }) {
            Text('接收电脑分享（Windows → 鸿蒙）')
              .fontSize(15)
              .fontWeight(FontWeight.Medium)
              .fontColor($r('app.color.text_primary'))
            DownloadPanel({ deviceId: this.savedPairing.deviceId, blocked: this.isPairing || this.isUploading,
              working: this.isDownloading })
          }
          .width('100%')
          .padding(16)
          .borderRadius(12)
          .backgroundColor($r('app.color.card_bg'))
          .alignItems(HorizontalAlign.Start)

          if (!this.pairingOnly) {
            Button('使用已保存连接')
              .attributeModifier(pillGlass(
                (!this.isChecking && !this.isPairing && !this.isScanning) ? 'secondary' : 'disabled'))
              .fontColor(
                (!this.isChecking && !this.isPairing && !this.isScanning)
                  ? $r('app.color.btn_secondary_text') : $r('app.color.btn_disabled_text'))
              .enabled(!this.isChecking && !this.isPairing && !this.isScanning)
              .onClick(() => {
                const saved = this.savedPairing;
                if (saved !== undefined) {
                  this.fillConnection(saved);
                }
              })
          }
        }
        if (!this.pairingOnly) {
          this.ProbeFields()
          P2DiagnosticsPanel()
          if (this.isDebug) {
            P1SpikePanel()
          }
        }
      }
      .width('100%')
      .constraintSize({ maxWidth: 480 })
      .padding(24)
      .alignItems(HorizontalAlign.Start)
    }
    .width('100%')
    .height('100%')
    .align(Alignment.Top)
    .scrollBar(BarState.Off)
    .backgroundColor($r('app.color.start_window_background'))
  }

  @Builder
  ProbeFields() {
      Column({ space: 20 }) {
        Column({ space: 8 }) {
          Text('Windows IPv4 地址')
          TextInput({ text: this.address, placeholder: '192.168.1.20' })
            .id('health-address')
            .accessibilityText('Windows IPv4 地址')
            .enabled(!this.isChecking && !this.isPairing)
            .onChange((value: string) => {
              this.address = value;
              this.status = '';
              this.wssStatus = '';
            })
        }
        .alignItems(HorizontalAlign.Start)
        Column({ space: 8 }) {
          Text('端口')
          TextInput({ text: this.port })
            .id('health-port')
            .accessibilityText('端口')
            .type(InputType.Number)
            .enabled(!this.isChecking && !this.isPairing)
            .onChange((value: string) => {
              this.port = value;
              this.status = '';
              this.wssStatus = '';
            })
        }
        .alignItems(HorizontalAlign.Start)
        Row() {
          Text('使用 HTTPS')
          Blank()
          Toggle({ type: ToggleType.Switch, isOn: this.useHttps })
            .id('health-https')
            .accessibilityText('使用 HTTPS')
            .enabled(!this.isChecking && !this.isPairing)
            .onChange((value: boolean) => {
              this.useHttps = value;
              this.status = '';
              this.wssStatus = '';
            })
        }
        .width('100%')
        if (this.useHttps) {
          Column({ space: 8 }) {
            Text('测试 CA（Base64 DER）')
            TextInput({ text: this.ca })
              .id('health-ca')
              .accessibilityText('测试 CA')
              .maxLength(7000)
              .enabled(!this.isChecking && !this.isPairing)
              .onChange((value: string) => {
                this.ca = value;
                this.status = '';
                this.wssStatus = '';
              })
          }
          .alignItems(HorizontalAlign.Start)
          Column({ space: 8 }) {
            Text('公钥 PIN（SHA-256 SPKI）')
            TextInput({ text: this.pin })
              .id('health-pin')
              .accessibilityText('公钥 PIN')
              .maxLength(64)
              .enabled(!this.isChecking && !this.isPairing)
              .onChange((value: string) => {
                this.pin = value;
                this.status = '';
              })
          }
          .alignItems(HorizontalAlign.Start)
        }
        Button('测试连接')
          .id('health-check')
          .width('100%')
          .attributeModifier(pillGlass(
            (!this.isChecking && !this.isScanning && !this.isPairing) ? 'primary' : 'disabled'))
          .fontColor(
            (!this.isChecking && !this.isScanning && !this.isPairing)
              ? '#FFFFFF' : $r('app.color.btn_disabled_text'))
          .enabled(!this.isChecking && !this.isScanning && !this.isPairing)
          .onClick(() => { this.checkHealth(); })
        if (this.status.length > 0) {
          Text(this.status)
            .id('health-status')
            .fontSize(16)
        }
        if (this.useHttps) {
          Button(this.isCheckingWss ? '正在测试 WSS…' : '测试控制通道（WSS）')
            .id('m0-wss-check')
            .width('100%')
            .attributeModifier(pillGlass(
              (!this.isCheckingWss && !this.isChecking && !this.isPairing &&
                !this.isScanning && !this.isUploading && !this.isDownloading) ? 'primary' : 'disabled'))
            .fontColor(
              (!this.isCheckingWss && !this.isChecking && !this.isPairing &&
                !this.isScanning && !this.isUploading && !this.isDownloading)
                ? '#FFFFFF' : $r('app.color.btn_disabled_text'))
            .enabled(!this.isCheckingWss && !this.isChecking && !this.isPairing &&
              !this.isScanning && !this.isUploading && !this.isDownloading)
            .onClick(() => { this.checkM0ControlWebSocket(); })
          if (this.wssStatus.length > 0) {
            Text(this.wssStatus)
              .id('m0-wss-status')
              .fontSize(16)
          }
        }
      }
      .width('100%')
      .alignItems(HorizontalAlign.Start)
  }
}
