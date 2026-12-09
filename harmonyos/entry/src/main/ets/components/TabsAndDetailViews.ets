import { common } from '@kit.AbilityKit';
import { DownloadPanel } from '../download/DownloadPanel';
import {
  cancelOutgoingRequest,
  confirmOutgoingPairCode,
  connectComputer,
  disconnectComputer,
  loadDiscoveryPreferences,
  loadPairedComputers,
  NearbyComputerItem,
  OutgoingPairRequestState,
  PairedComputerItem,
  pollOutgoingRequest,
  removePairedComputer,
  requestConnection,
  scanNearbyComputers,
  setDefaultComputer,
  subscribeControlEvents,
  unsubscribeControlEvents,
  updateComputerAddress
} from '../services/DiscoveryUiBridge';

function emptyOutgoingState(): OutgoingPairRequestState {
  return {
    active: false,
    targetName: '',
    targetEndpoint: '',
    verificationCode: '',
    statusText: '',
    isError: false,
    requestId: '',
    targetInstanceId: '',
    pollToken: '',
    userConfirmedCode: false,
    peerApproved: false,
    approvedDeviceId: '',
    approvedCredential: ''
  };
}

@Component
export struct ReceiveShareView {
  @Prop hasPairing: boolean = false;
  @Prop pairedEndpoint: string = '';
  @Prop pairedDeviceId: string = '';
  onOpenPair: () => void = () => {};
  onRefreshPairing: () => void = () => {};
  @State private isDownloading: boolean = false;

  build() {
    Column({ space: 12 }) {
      if (!this.hasPairing) {
        Column({ space: 12 }) {
          Text('当前尚未配对 Windows 电脑')
            .fontSize(16)
            .fontWeight(FontWeight.Medium)
          Text('请先扫描电脑端生成的配对二维码完成连接，配对后即可在此查找并下载电脑分享的文件。')
            .fontSize(13)
            .fontColor('#666666')
          Row({ space: 8 }) {
            Button('去扫码配对')
              .id('receive-go-pair')
              .onClick(() => this.onOpenPair())
            Button('刷新配对状态')
              .id('receive-refresh-pair')
              .backgroundColor('#E6E8EB')
              .fontColor('#182431')
              .onClick(() => this.onRefreshPairing())
          }
        }
        .width('100%')
        .padding(16)
        .backgroundColor('#FFFFFF')
        .borderRadius(12)
        .alignItems(HorizontalAlign.Start)
      } else {
        Column({ space: 10 }) {
          Text(`已配对电脑：${this.pairedEndpoint}`)
            .fontSize(16)
            .fontWeight(FontWeight.Medium)
          Text(`设备 ID：${this.pairedDeviceId}`)
            .fontSize(13)
            .fontColor('#666666')
          Button('扫码更换 / 发送文件')
            .enabled(!this.isDownloading)
            .onClick(() => this.onOpenPair())
        }
        .width('100%')
        .padding(16)
        .backgroundColor('#FFFFFF')
        .borderRadius(12)
        .alignItems(HorizontalAlign.Start)

        Column({ space: 10 }) {
          Text('接收电脑分享（Windows → 鸿蒙）')
            .fontSize(15)
            .fontWeight(FontWeight.Medium)
          DownloadPanel({ deviceId: this.pairedDeviceId, blocked: false, working: $isDownloading })
        }
        .width('100%')
        .padding(16)
        .backgroundColor('#FFFFFF')
        .borderRadius(12)
        .alignItems(HorizontalAlign.Start)
      }
    }
    .width('100%')
    .padding(16)
    .alignItems(HorizontalAlign.Start)
  }
}

@Component
export struct DevicesTabView {
  @Prop hasPairing: boolean = false;
  @Prop pairedEndpoint: string = '';
  @Prop @Watch('onPairingChanged') pairedDeviceId: string = '';
  onOpenRoute: (route: string) => void = () => {};
  onRefreshPairing: () => void = () => {};

  @State private nearbyComputers: NearbyComputerItem[] = [];
  @State private pairedComputers: PairedComputerItem[] = [];
  @State private outgoing: OutgoingPairRequestState = emptyOutgoingState();
  @State private scanning: boolean = false;
  @State private scanStatus: string = '';
  @State private scanFailed: boolean = false;
  @State private actionStatus: string = '';
  @State private actionFailed: boolean = false;
  @State private autoScanEnabled: boolean = true;
  @State private connectingDeviceId: string = '';
  @State private editingEndpointDeviceId: string = '';
  @State private editingEndpointInput: string = '';
  @State private savingEndpointDeviceId: string = '';
  private pollTimer: number = -1;
  private pollingInFlight: boolean = false;
  private actionStatusTimer: number = -1;
  private controlHandler: () => void = () => {};

  aboutToAppear(): void {
    this.controlHandler = () => {
      this.reloadPaired();
    };
    subscribeControlEvents(this.controlHandler);
    this.refreshAll();
  }

  aboutToDisappear(): void {
    this.stopPolling();
    this.clearActionStatusTimer();
    unsubscribeControlEvents(this.controlHandler);
  }

  private onPairingChanged(): void {
    this.reloadPaired();
    this.prunePairedFromNearby();
  }

  private hostContext(): common.Context | undefined {
    return this.getUIContext().getHostContext();
  }

  private async refreshAll(): Promise<void> {
    const context = this.hostContext();
    if (context !== undefined) {
      const prefs = await loadDiscoveryPreferences(context);
      this.autoScanEnabled = prefs.autoScanEnabled;
    }
    this.pairedComputers = await loadPairedComputers(context);
    if (this.autoScanEnabled && this.nearbyComputers.length === 0 && !this.scanning) {
      this.startScan();
    }
    this.prunePairedFromNearby();
  }

  private async reloadPaired(): Promise<void> {
    this.pairedComputers = await loadPairedComputers(this.hostContext());
    this.prunePairedFromNearby();
  }

  private prunePairedFromNearby(): void {
    const pairedEndpoints: Set<string> = new Set<string>();
    for (let index = 0; index < this.pairedComputers.length; index++) {
      if (!this.pairedComputers[index].needsRepairing) {
        pairedEndpoints.add(this.pairedComputers[index].endpoint);
      }
    }
    if (this.pairedEndpoint.length > 0) {
      const endpointNeedsRepairing = this.pairedComputers.some((c: PairedComputerItem) =>
        c.endpoint === this.pairedEndpoint && c.needsRepairing);
      if (!endpointNeedsRepairing) {
        pairedEndpoints.add(this.pairedEndpoint);
      }
    }
    const filtered: NearbyComputerItem[] = [];
    for (let index = 0; index < this.nearbyComputers.length; index++) {
      const item = this.nearbyComputers[index];
      if (!item.isPaired && !pairedEndpoints.has(item.address + ':' + String(item.port))) {
        filtered.push(item);
      }
    }
    if (filtered.length !== this.nearbyComputers.length) {
      this.nearbyComputers = filtered;
      if (filtered.length === 0 && !this.scanFailed) {
        this.scanStatus = '附近未发现新的未配对电脑（已连接过的电脑已在下方列表显示）。';
      }
    }
  }

  private async startScan(): Promise<void> {
    if (this.scanning) {
      return;
    }
    const context = this.hostContext();
    if (context === undefined) {
      return;
    }
    this.scanning = true;
    this.scanFailed = false;
    this.scanStatus = '正在扫描同一局域网内的电脑…';
    const result = await scanNearbyComputers(context);
    this.nearbyComputers = result.computers;
    this.scanStatus = result.statusText;
    this.scanFailed = result.isError;
    this.prunePairedFromNearby();
    this.scanning = false;
  }

  private stopPolling(): void {
    if (this.pollTimer >= 0) {
      clearTimeout(this.pollTimer);
      this.pollTimer = -1;
    }
  }

  private clearActionStatusTimer(): void {
    if (this.actionStatusTimer >= 0) {
      clearTimeout(this.actionStatusTimer);
      this.actionStatusTimer = -1;
    }
  }

  private showActionStatus(text: string, failed: boolean, autoDismiss: boolean = true): void {
    this.clearActionStatusTimer();
    this.actionStatus = text;
    this.actionFailed = failed;
    if (autoDismiss && text.length > 0) {
      this.actionStatusTimer = setTimeout(() => {
        this.actionStatus = '';
        this.actionFailed = false;
        this.actionStatusTimer = -1;
      }, 3500);
    }
  }

  private startPolling(): void {
    this.stopPolling();
    this.scheduleNextPoll();
  }

  private scheduleNextPoll(): void {
    this.stopPolling();
    if (!this.outgoing.active) {
      return;
    }
    this.pollTimer = setTimeout(() => {
      this.pollTimer = -1;
      this.tickOutgoing();
    }, 1500);
  }

  private async tickOutgoing(): Promise<void> {
    if (this.pollingInFlight) {
      return;
    }
    this.pollingInFlight = true;
    let continuePolling = true;
    try {
      const context = this.hostContext();
      if (context === undefined || !this.outgoing.active) {
        continuePolling = false;
        return;
      }
      const current = this.outgoing;
      const next = await pollOutgoingRequest(context, current);
      if (!this.outgoing.active || this.outgoing.requestId !== current.requestId) {
        continuePolling = false;
        return;
      }
      this.outgoing = next;
      if (!next.active) {
        continuePolling = false;
        if (!next.isError) {
          this.showActionStatus(next.statusText, false, true);
          await this.reloadPaired();
          this.onRefreshPairing();
        }
      }
    } finally {
      this.pollingInFlight = false;
      if (continuePolling && this.outgoing.active) {
        this.scheduleNextPoll();
      }
    }
  }

  private async beginRequest(target: NearbyComputerItem): Promise<void> {
    if (this.outgoing.active) {
      return;
    }
    const context = this.hostContext();
    if (context === undefined) {
      return;
    }
    this.showActionStatus('', false, false);
    this.outgoing = {
      active: true,
      targetName: target.deviceName,
      targetEndpoint: `${target.address}:${target.port}`,
      verificationCode: '',
      statusText: '正在向电脑发起连接请求，请稍候…',
      isError: false,
      requestId: '',
      targetInstanceId: target.instanceId,
      pollToken: '',
      userConfirmedCode: false,
      peerApproved: false,
      approvedDeviceId: '',
      approvedCredential: ''
    };
    const next = await requestConnection(context, target);
    if (this.outgoing.targetEndpoint !== next.targetEndpoint) {
      return;
    }
    if (next.active) {
      this.outgoing = next;
      this.startPolling();
      return;
    }
    this.outgoing = emptyOutgoingState();
    this.showActionStatus(next.statusText.length > 0 ? next.statusText : '未能发起连接请求，请稍后重试。',
      next.isError, true);
  }

  private cancelWaiting(): void {
    this.stopPolling();
    this.outgoing = cancelOutgoingRequest(this.outgoing);
  }

  private async confirmCodeMatch(): Promise<void> {
    const context = this.hostContext();
    if (context === undefined) {
      return;
    }
    const next = await confirmOutgoingPairCode(context, this.outgoing);
    this.outgoing = next;
    if (!next.active) {
      this.stopPolling();
      this.showActionStatus(next.statusText, next.isError, true);
      await this.reloadPaired();
      this.onRefreshPairing();
    }
  }

  private async makeDefault(deviceId: string): Promise<void> {
    const context = this.hostContext();
    if (context === undefined) {
      return;
    }
    const result = await setDefaultComputer(context, deviceId);
    this.showActionStatus(result.statusText, result.isError, true);
    await this.reloadPaired();
    this.onRefreshPairing();
  }

  private async deletePairing(deviceId: string): Promise<void> {
    const context = this.hostContext();
    if (context === undefined) {
      return;
    }
    const result = await removePairedComputer(context, deviceId);
    this.showActionStatus(result.statusText, result.isError, true);
    await this.reloadPaired();
    this.onRefreshPairing();
  }

  private async connectPaired(deviceId: string): Promise<void> {
    const context = this.hostContext();
    if (context === undefined) {
      return;
    }
    if (this.connectingDeviceId.length > 0) {
      return;
    }
    this.connectingDeviceId = deviceId;
    this.showActionStatus('正在连接该电脑…', false, false);
    try {
      const result = await connectComputer(context, deviceId);
      this.showActionStatus(result.statusText, result.isError, true);
      if (result.isError) {
        this.getUIContext().getPromptAction().showToast({ message: result.statusText, duration: 2800 });
      }
    } finally {
      this.connectingDeviceId = '';
      await this.reloadPaired();
      this.onRefreshPairing();
    }
  }

  private async disconnectPaired(deviceId: string): Promise<void> {
    const result = disconnectComputer(deviceId);
    this.showActionStatus(result.statusText, result.isError, true);
    await this.reloadPaired();
    this.onRefreshPairing();
  }

  private toggleEditEndpoint(item: PairedComputerItem): void {
    if (this.editingEndpointDeviceId === item.deviceId) {
      this.editingEndpointDeviceId = '';
      this.editingEndpointInput = '';
      return;
    }
    this.editingEndpointDeviceId = item.deviceId;
    this.editingEndpointInput = item.endpoint;
  }

  private async submitEndpointUpdate(item: PairedComputerItem): Promise<void> {
    const context = this.hostContext();
    if (context === undefined || this.savingEndpointDeviceId.length > 0) {
      return;
    }
    this.savingEndpointDeviceId = item.deviceId;
    this.showActionStatus('正在校验新地址的电脑证书与身份…', false, false);
    try {
      const parts = item.endpoint.split(':');
      const defPort = parts.length > 1 ? parts[1] : '8443';
      const res = await updateComputerAddress(context, item.deviceId, this.editingEndpointInput, defPort);
      this.showActionStatus(res.statusText, res.isError, true);
      if (res.success) {
        this.editingEndpointDeviceId = '';
        this.editingEndpointInput = '';
      }
    } finally {
      this.savingEndpointDeviceId = '';
      await this.reloadPaired();
      this.onRefreshPairing();
    }
  }

  @Builder
  NearbyRow(item: NearbyComputerItem) {
    Row({ space: 10 }) {
      Column({ space: 3 }) {
        Text(item.deviceName.length > 0 ? item.deviceName : '鸿蒙电脑')
          .fontSize(14)
          .fontColor('#182431')
          .fontWeight(FontWeight.Medium)
        Text(`${item.address}:${item.port}`)
          .fontSize(12)
          .fontColor('#666666')
      }
      .alignItems(HorizontalAlign.Start)
      .layoutWeight(1)

      if (item.isPaired) {
        Text('已配对')
          .fontSize(11)
          .fontColor('#15803D')
          .backgroundColor('#F0FDF4')
          .padding({ left: 8, right: 8, top: 3, bottom: 3 })
          .borderRadius(4)
      } else {
        Button('请求连接')
          .id(`nearby-request-${item.instanceId}`)
          .fontSize(12)
          .height(30)
          .enabled(!this.outgoing.active)
          .onClick(() => { this.beginRequest(item); })
      }
    }
    .width('100%')
    .padding({ top: 8, bottom: 8 })
  }

  @Builder
  PairedRow(item: PairedComputerItem) {
    Column({ space: 8 }) {
      Row({ space: 8 }) {
        Text(item.deviceName)
          .fontSize(14)
          .fontColor('#182431')
          .fontWeight(FontWeight.Medium)
        if (item.needsRepairing && !item.isOnline) {
          Text('⚠ 需重新配对')
            .fontSize(11)
            .fontColor('#FFFFFF')
            .backgroundColor('#D97706')
            .padding({ left: 8, right: 8, top: 3, bottom: 3 })
            .borderRadius(4)
        } else {
          Text(this.connectingDeviceId === item.deviceId ? '连接中…' : (item.isOnline ? '● 在线' : '○ 离线'))
            .fontSize(11)
            .fontColor('#FFFFFF')
            .backgroundColor(this.connectingDeviceId === item.deviceId
              ? '#0A59F7'
              : (item.isOnline ? '#1E8E3E' : '#6B7280'))
            .padding({ left: 8, right: 8, top: 3, bottom: 3 })
            .borderRadius(4)
        }
        if (item.isDefault) {
          Text('★ 默认电脑')
            .fontSize(11)
            .fontColor('#8A5A00')
            .backgroundColor('#FFF4D6')
            .padding({ left: 8, right: 8, top: 3, bottom: 3 })
            .borderRadius(4)
        }
        Blank()
      }
      .width('100%')

      Text(`端点：${item.endpoint}`)
        .fontSize(12)
        .fontColor('#666666')
        .width('100%')
      if (item.needsRepairing && !item.isOnline) {
        Text('电脑端凭证已失效，可重新发起配对或手动删除')
          .fontSize(11)
          .fontColor('#D97706')
          .width('100%')
      } else {
        Text(item.isOnline ? '安全控制通道已连接' : item.lastSeenText)
          .fontSize(11)
          .fontColor('#999999')
          .width('100%')
      }

      Row({ space: 8 }) {
        if (this.pairedComputers.length > 1 && !item.isDefault) {
          Button('设为默认')
            .id(`paired-default-${item.deviceId}`)
            .fontSize(12)
            .height(30)
            .backgroundColor('#E6E8EB')
            .fontColor('#182431')
            .onClick(() => { this.makeDefault(item.deviceId); })
        }
        Button(this.editingEndpointDeviceId === item.deviceId ? '收起地址' : '修改地址')
          .id('paired-edit-addr-' + item.deviceId)
          .fontSize(12)
          .height(30)
          .backgroundColor('#E6E8EB')
          .fontColor('#182431')
          .onClick(() => { this.toggleEditEndpoint(item); })
        Button(this.connectingDeviceId === item.deviceId ? '连接中…' : '连接')
          .id('paired-connect-' + item.deviceId)
          .fontSize(12)
          .height(30)
          .enabled(!item.isOnline && !item.needsRepairing && this.connectingDeviceId.length === 0)
          .onClick(() => { this.connectPaired(item.deviceId); })
        Button('断开连接')
          .id('paired-disconnect-' + item.deviceId)
          .fontSize(12)
          .height(30)
          .backgroundColor('#E6E8EB')
          .fontColor('#182431')
          .enabled(item.isOnline && this.connectingDeviceId.length === 0)
          .onClick(() => { this.disconnectPaired(item.deviceId); })
        Button('删除配对并撤销授权')
          .id('paired-delete-' + item.deviceId)
          .fontSize(12)
          .height(30)
          .backgroundColor('#FDE8E4')
          .fontColor('#D93026')
          .onClick(() => { this.deletePairing(item.deviceId); })
      }
      .width('100%')

      if (this.editingEndpointDeviceId === item.deviceId) {
        Row({ space: 8 }) {
          TextInput({ text: this.editingEndpointInput, placeholder: '例如 192.168.1.20:8443' })
            .id('paired-addr-input-' + item.deviceId)
            .fontSize(12)
            .height(34)
            .layoutWeight(1)
            .onChange((val: string) => { this.editingEndpointInput = val; })
          Button(this.savingEndpointDeviceId === item.deviceId ? '验证中…' : '验证保存')
            .id('paired-addr-save-' + item.deviceId)
            .fontSize(12)
            .height(34)
            .enabled(this.savingEndpointDeviceId.length === 0)
            .onClick(() => { this.submitEndpointUpdate(item); })
        }
        .width('100%')
      }
    }
    .width('100%')
    .padding({ top: 8, bottom: 8 })
  }

  @Builder
  OutgoingBanner() {
    Column({ space: 8 }) {
      Row({ space: 8 }) {
        Text(this.outgoing.isError ? '连接请求未完成' : '等待电脑端确认连接')
          .fontSize(14)
          .fontWeight(FontWeight.Medium)
          .fontColor(this.outgoing.isError ? '#D93026' : '#0A59F7')
        Blank()
        if (this.outgoing.verificationCode.length === 0) {
          Button('取消等待')
            .id('outgoing-cancel')
            .fontSize(12)
            .height(28)
            .backgroundColor('#E6E8EB')
            .fontColor('#182431')
            .onClick(() => { this.cancelWaiting(); })
        }
      }
      .width('100%')

      if (this.outgoing.verificationCode.length > 0) {
        Text('核验码')
          .fontSize(11)
          .fontColor('#666666')
          .width('100%')
        Text(this.outgoing.verificationCode)
          .id('outgoing-verify-code')
          .fontSize(30)
          .fontWeight(FontWeight.Bold)
          .fontColor('#0A59F7')
          .width('100%')
        Row({ space: 8 }) {
          Button(this.outgoing.userConfirmedCode ? '已确认号码一致（等待电脑端）' : '号码一致，确认连接')
            .id('outgoing-confirm-code')
            .fontSize(12)
            .height(32)
            .layoutWeight(1)
            .enabled(!this.outgoing.userConfirmedCode)
            .onClick(() => { this.confirmCodeMatch(); })
          Button('号码不符，取消')
            .id('outgoing-cancel-code')
            .fontSize(12)
            .height(32)
            .backgroundColor('#E6E8EB')
            .fontColor('#182431')
            .onClick(() => { this.cancelWaiting(); })
        }
        .width('100%')
      }

      Text(this.outgoing.statusText.length > 0
        ? this.outgoing.statusText
        : `请在电脑端核对核验码并点击「允许连接」。目标：${this.outgoing.targetName}（${this.outgoing.targetEndpoint}）`)
        .fontSize(12)
        .fontColor(this.outgoing.isError ? '#D93026' : '#465367')
        .width('100%')
    }
    .width('100%')
    .padding(12)
    .borderRadius(8)
    .backgroundColor(this.outgoing.isError ? '#FFF2F0' : '#EEF4FF')
  }

  build() {
    Column({ space: 12 }) {
      Column({ space: 10 }) {
        Text('附近可用电脑')
          .fontSize(16)
          .fontWeight(FontWeight.Medium)
        Row({ space: 8 }) {
          Button(this.scanning ? '正在扫描…' : '扫描附近电脑')
            .id('devices-scan-nearby')
            .layoutWeight(1)
            .enabled(!this.scanning)
            .onClick(() => { this.startScan(); })
          Button('扫码配对')
            .id('devices-pair-qr')
            .layoutWeight(1)
            .backgroundColor('#E6E8EB')
            .fontColor('#182431')
            .onClick(() => this.onOpenRoute('PairAndUpload'))
        }
        .width('100%')

        if (this.outgoing.active) {
          this.OutgoingBanner()
        } else if (this.nearbyComputers.length > 0) {
          ForEach(this.nearbyComputers, (item: NearbyComputerItem) => {
            this.NearbyRow(item)
          }, (item: NearbyComputerItem) => item.instanceId + '|' + item.deviceName + '|' + item.address + ':' + String(item.port) + '|' + (item.isPaired ? '1' : '0'))
        } else {
          Text(this.scanStatus.length > 0
            ? this.scanStatus
            : '点击「扫描附近电脑」查找同一局域网内正在等待连接的电脑。若两端不在同一网段，请使用「扫码配对」。')
            .id('devices-nearby-empty')
            .fontSize(13)
            .fontColor(this.scanFailed ? '#D93026' : '#666666')
            .width('100%')
        }
      }
      .width('100%')
      .padding(16)
      .backgroundColor('#FFFFFF')
      .borderRadius(12)
      .alignItems(HorizontalAlign.Start)

      Column({ space: 10 }) {
        Text('已配对电脑')
          .fontSize(16)
          .fontWeight(FontWeight.Medium)
        if (this.pairedComputers.length > 0) {
          ForEach(this.pairedComputers, (item: PairedComputerItem) => {
            this.PairedRow(item)
          }, (item: PairedComputerItem) => item.deviceId + '|' + (item.isOnline ? '1' : '0') + '|' + (this.connectingDeviceId === item.deviceId ? '1' : '0') + '|' + (item.isDefault ? '1' : '0') + '|' + item.deviceName + '|' + item.endpoint + '|' + item.lastSeenText + '|' + String(this.pairedComputers.length) + '|' + (item.needsRepairing ? '1' : '0') + '|' + (this.editingEndpointDeviceId === item.deviceId ? '1' : '0') + '|' + (this.savingEndpointDeviceId === item.deviceId ? '1' : '0'))
        } else {
          Text('还没有已保存的配对电脑。完成一次扫码配对或连接审批后，电脑会保存在这里，重启后无需重新扫码。')
            .id('devices-paired-empty')
            .fontSize(13)
            .fontColor('#666666')
            .width('100%')
        }
        if (this.actionStatus.length > 0) {
          Text(this.actionStatus)
            .id('devices-action-status')
            .fontSize(12)
            .fontColor(this.actionFailed ? '#D93026' : '#15803D')
            .width('100%')
        }
      }
      .width('100%')
      .padding(16)
      .backgroundColor('#FFFFFF')
      .borderRadius(12)
      .alignItems(HorizontalAlign.Start)
    }
    .width('100%')
    .padding(16)
    .alignItems(HorizontalAlign.Start)
  }
}

@Component
export struct TransfersTabView {
  @Prop hasPairing: boolean = false;
  @Prop pairedEndpoint: string = '';
  onOpenRoute: (route: string) => void = () => {};

  build() {
    Column({ space: 12 }) {
      Column({ space: 10 }) {
        Text('接收电脑分享（Windows → 鸿蒙）')
          .fontSize(16)
          .fontWeight(FontWeight.Medium)
        Text(this.hasPairing ? '当前目标：' + this.pairedEndpoint : '当前未配对电脑')
          .fontSize(13)
          .fontColor('#666666')
        Text('查找电脑端已确认分享的文件，校验 SHA-256 后保存到手机目录。')
          .fontSize(13)
          .fontColor('#666666')
        Button('打开接收面板')
          .id('transfers-receive-share')
          .width('100%')
          .onClick(() => this.onOpenRoute('ReceiveShare'))
      }
      .width('100%')
      .padding(16)
      .backgroundColor('#FFFFFF')
      .borderRadius(12)
      .alignItems(HorizontalAlign.Start)

      Column({ space: 10 }) {
        Text('发送文件到电脑（鸿蒙 → Windows）')
          .fontSize(16)
          .fontWeight(FontWeight.Medium)
        Text('选择手机文件分块上传至电脑收件箱，支持中断后继续上传与整文件 SHA-256 校验。')
          .fontSize(13)
          .fontColor('#666666')
        Button('选择文件发送')
          .id('transfers-send-file')
          .width('100%')
          .onClick(() => this.onOpenRoute('PairAndUpload'))
      }
      .width('100%')
      .padding(16)
      .backgroundColor('#FFFFFF')
      .borderRadius(12)
      .alignItems(HorizontalAlign.Start)

      Column({ space: 10 }) {
        Text('文本与剪贴板发送')
          .fontSize(16)
          .fontWeight(FontWeight.Medium)
        Text('将手机剪贴板文本或手动输入的草稿发送到已配对电脑。')
          .fontSize(13)
          .fontColor('#666666')
        Button('文本与剪贴板发送')
          .id('open-send-confirm')
          .width('100%')
          .onClick(() => this.onOpenRoute('SendConfirm'))
      }
      .width('100%')
      .padding(16)
      .backgroundColor('#FFFFFF')
      .borderRadius(12)
      .alignItems(HorizontalAlign.Start)

      Column({ space: 10 }) {
        Text('共享手机屏幕')
          .fontSize(16)
          .fontWeight(FontWeight.Medium)
        Text('将手机屏幕画面推送到已配对电脑的投屏窗口。')
          .fontSize(13)
          .fontColor('#666666')
        Button('共享手机屏幕')
          .id('open-screen-share')
          .width('100%')
          .backgroundColor('#E6E8EB')
          .fontColor('#182431')
          .onClick(() => this.onOpenRoute('ScreenShare'))
      }
      .width('100%')
      .padding(16)
      .backgroundColor('#FFFFFF')
      .borderRadius(12)
      .alignItems(HorizontalAlign.Start)
    }
    .width('100%')
    .padding(16)
    .alignItems(HorizontalAlign.Start)
  }
}

@Component
export struct DeviceDetailView {
  @Prop hasPairing: boolean = false;
  @Prop pairedEndpoint: string = '';
  @Prop pairedDeviceId: string = '';
  onOpenRoute: (route: string) => void = () => {};

  build() {
    Column({ space: 12 }) {
      if (!this.hasPairing) {
        Column({ space: 10 }) {
          Text('尚未配对电脑')
            .fontSize(18)
            .fontWeight(FontWeight.Medium)
          Text('当前没有已保存的配对电脑。请在电脑端打开鸿窗互联生成配对二维码，然后使用手机扫码完成配对。')
            .fontSize(13)
            .fontColor('#666666')
          Button('去扫码配对')
            .width('100%')
            .onClick(() => this.onOpenRoute('PairAndUpload'))
        }
        .width('100%')
        .alignItems(HorizontalAlign.Start)
      } else {
        Column({ space: 10 }) {
          Text('Windows 电脑')
            .fontSize(18)
            .fontWeight(FontWeight.Medium)
          Text(`端点：${this.pairedEndpoint}`)
            .fontSize(13)
            .fontColor('#666666')
          Text(`设备 ID：${this.pairedDeviceId}`)
            .fontSize(13)
            .fontColor('#666666')
          Text('重新扫描新二维码将自动更新保存的连接凭证；电脑端停止会话后旧凭证自动失效。')
            .fontSize(13)
            .fontColor('#666666')
          Button('发送文件到电脑')
            .width('100%')
            .onClick(() => this.onOpenRoute('PairAndUpload'))
          Button('接收电脑分享')
            .width('100%')
            .backgroundColor('#E6E8EB')
            .fontColor('#182431')
            .onClick(() => this.onOpenRoute('ReceiveShare'))
          Button('更换配对二维码')
            .width('100%')
            .backgroundColor('#E6E8EB')
            .fontColor('#182431')
            .onClick(() => this.onOpenRoute('PairAndUpload'))
        }
        .width('100%')
        .alignItems(HorizontalAlign.Start)
      }
    }
    .width('100%')
    .padding(16)
    .alignItems(HorizontalAlign.Start)
  }
}
