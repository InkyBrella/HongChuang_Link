/**
 * @file 底部导航页签、统一目标电脑状态头部卡片、文件收发历史列表、独立发送/接收专页与设备列表视图。
 */
import { common } from '@kit.AbilityKit';
import { HarmonyIcon } from './HarmonyIcons';
import { pillGlass } from './ImmersiveGlass';
import { DownloadPanel } from '../download/DownloadPanel';
import { UploadPanel } from '../upload/UploadPanel';
import { ScreenShareStatus } from '../model/FrontendModels';
import {
  clearFileTransferHistory,
  FileTransferDirection,
  FileTransferHistoryItem,
  formatTransferBytes,
  formatTransferTime,
  loadFileTransferHistory,
  removeFileTransferHistoryItem,
  subscribeTransferHistoryChanged,
  TransferHistoryChangedListener,
  unsubscribeTransferHistoryChanged
} from '../services/TransferHistoryStore';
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

/**
 * 4 个业务子页面与传输首页共用的统一目标电脑头部卡片：
 * 醒目展示电脑名称与实时在线状态（替代原始 IP:端口），仅在尚未配对时引导去配对。
 */
@Component
export struct TargetComputerHeaderCard {
  @Prop hasPairing: boolean = false;
  @Prop computerName: string = '';
  @Prop isOnline: boolean = false;
  @Prop needsRepairing: boolean = false;
  @Prop showManageAction: boolean = false;
  onGoManageDevices: () => void = () => {};
  onGoQrPair: () => void = () => {};

  build() {
    Column({ space: 12 }) {
      if (!this.hasPairing) {
        Row({ space: 10 }) {
          Stack({ alignContent: Alignment.Center }) {
            HarmonyIcon({ name: 'laptop', iconSize: 22, iconColor: $r('app.color.text_secondary'), strokeWidthValue: 1.8 })
          }
          .width(44)
          .height(44)
          .borderRadius(14)
          .backgroundColor($r('app.color.card_subtle_bg'))

          Column({ space: 3 }) {
            Row({ space: 8 }) {
              Text('未配对电脑')
                .fontSize(17)
                .fontWeight(FontWeight.Bold)
                .fontColor($r('app.color.text_primary'))
              Text('未连接')
                .fontSize(11)
                .fontColor('#FFFFFF')
                .backgroundColor('#6B7280')
                .padding({ left: 8, right: 8, top: 2, bottom: 2 })
                .borderRadius(999)
            }
            Text('请在「设备」页连接或扫码绑定')
              .fontSize(12)
              .fontColor($r('app.color.text_secondary'))
          }
          .alignItems(HorizontalAlign.Start)
          .layoutWeight(1)
        }
        .width('100%')

        Row({ space: 10 }) {
          Button('去设备页连接', { type: ButtonType.Capsule })
            .id('target-go-devices')
            .layoutWeight(1)
            .height(38)
            .fontSize(13)
            .attributeModifier(pillGlass('primary'))
            .fontColor('#FFFFFF')
            .onClick(() => this.onGoManageDevices())
          Button('扫码配对', { type: ButtonType.Capsule })
            .id('target-go-qr-pair')
            .layoutWeight(1)
            .height(38)
            .fontSize(13)
            .attributeModifier(pillGlass('secondary'))
            .fontColor($r('app.color.btn_secondary_text'))
            .onClick(() => this.onGoQrPair())
        }
        .width('100%')
      } else {
        Row({ space: 12 }) {
          // 超级终端风格：手机 ↔ 电脑互联双图标视觉锚点
          Stack({ alignContent: Alignment.Center }) {
            HarmonyIcon({
              name: 'laptop',
              iconSize: 22,
              iconColor: this.isOnline ? $r('app.color.brand_primary') : $r('app.color.text_secondary'),
              strokeWidthValue: 1.9
            })
          }
          .width(46)
          .height(46)
          .borderRadius(16)
          .backgroundColor(this.isOnline ? $r('app.color.card_bg') : $r('app.color.card_subtle_bg'))
          .border({ width: 0.8, color: $r('app.color.card_border') })

          Column({ space: 4 }) {
            Row({ space: 8 }) {
              Text(this.computerName.length > 0 ? this.computerName : 'Windows 电脑')
                .id('target-computer-name')
                .fontSize(18)
                .fontWeight(FontWeight.Bold)
                .fontColor($r('app.color.text_primary'))
                .maxLines(1)
                .textOverflow({ overflow: TextOverflow.Ellipsis })
                .layoutWeight(1)
            }
            .width('100%')

            Row({ space: 6 }) {
              if (this.needsRepairing && !this.isOnline) {
                Text('⚠ 需重新配对')
                  .fontSize(11)
                  .fontWeight(FontWeight.Medium)
                  .fontColor('#FFFFFF')
                  .backgroundColor('#D97706')
                  .padding({ left: 8, right: 8, top: 2, bottom: 2 })
                  .borderRadius(999)
              } else {
                Row({ space: 5 }) {
                  Circle()
                    .width(6)
                    .height(6)
                    .fill(this.isOnline ? $r('app.color.online_dot') : '#9CA3AF')
                  Text(this.isOnline ? '已互联' : '离线')
                    .fontSize(11)
                    .fontWeight(FontWeight.Medium)
                    .fontColor(this.isOnline ? $r('app.color.status_success_fg') : $r('app.color.text_secondary'))
                }
                .padding({ left: 8, right: 8, top: 2, bottom: 2 })
                .borderRadius(999)
                .backgroundColor(this.isOnline ? $r('app.color.status_success_bg') : $r('app.color.card_subtle_bg'))
              }
              Row({ space: 4 }) {
                Text('手机')
                  .fontSize(11)
                  .fontColor($r('app.color.text_muted'))
                HarmonyIcon({
                  name: 'transfer',
                  iconSize: 12,
                  iconColor: $r('app.color.text_muted'),
                  strokeWidthValue: 1.8
                })
                Text('电脑')
                  .fontSize(11)
                  .fontColor($r('app.color.text_muted'))
              }
              .alignItems(VerticalAlign.Center)
            }
          }
          .alignItems(HorizontalAlign.Start)
          .layoutWeight(1)

          if (this.showManageAction) {
            Button('管理', { type: ButtonType.Capsule })
              .fontSize(12)
              .height(30)
              .padding({ left: 12, right: 12 })
              .attributeModifier(pillGlass('cardOutline'))
              .fontColor($r('app.color.text_primary'))
              .onClick(() => this.onGoManageDevices())
          }
        }
        .width('100%')

        if (this.needsRepairing && !this.isOnline) {
          Text('凭证已失效，请前往「设备」页重新配对')
            .fontSize(12)
            .fontColor($r('app.color.status_warning_fg'))
            .width('100%')
        }
      }
    }
    .width('100%')
    .padding(18)
    .borderRadius(24)
    .linearGradient({
      direction: GradientDirection.RightBottom,
      colors: this.hasPairing && this.isOnline
        ? [[$r('app.color.hero_card_bg_start'), 0.0], [$r('app.color.hero_card_bg_end'), 1.0]]
        : [[$r('app.color.card_bg'), 0.0], [$r('app.color.card_bg'), 1.0]]
    })
    .border({ width: 0.8, color: $r('app.color.card_border') })
    .shadow({ radius: 18, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 6 })
    .alignItems(HorizontalAlign.Start)
  }
}

/**
 * 已发送 / 已接收文件持久化历史记录卡片。
 */
@Component
export struct FileTransferHistoryCard {
  @Prop transferDirection: FileTransferDirection = 'received';
  @State private items: FileTransferHistoryItem[] = [];
  private historyListener: TransferHistoryChangedListener = () => {};

  aboutToAppear(): void {
    this.historyListener = () => {
      this.reloadHistory();
    };
    subscribeTransferHistoryChanged(this.historyListener);
    this.reloadHistory();
  }

  aboutToDisappear(): void {
    unsubscribeTransferHistoryChanged(this.historyListener);
  }

  private hostContext(): common.Context | undefined {
    return this.getUIContext().getHostContext();
  }

  private async reloadHistory(): Promise<void> {
    const ctx = this.hostContext();
    if (ctx === undefined) {
      return;
    }
    try {
      this.items = await loadFileTransferHistory(ctx, this.transferDirection);
    } catch (_) {
    }
  }

  private async removeItem(id: string): Promise<void> {
    const ctx = this.hostContext();
    if (ctx === undefined) {
      return;
    }
    await removeFileTransferHistoryItem(ctx, this.transferDirection, id).catch(() => {});
  }

  private async clearAll(): Promise<void> {
    const ctx = this.hostContext();
    if (ctx === undefined || this.items.length === 0) {
      return;
    }
    const label = this.transferDirection === 'sent' ? '已发送文件记录' : '已接收文件记录';
    const res = await this.getUIContext().getPromptAction().showDialog({
      title: '确认清空' + label,
      message: '仅清空应用内的传输历史列表，不会删除已保存在磁盘上的实际文件。',
      buttons: [
        { text: '取消', color: '#666666' },
        { text: '确认清空', color: '#D93026' }
      ]
    });
    if (res.index !== 1) {
      return;
    }
    await clearFileTransferHistory(ctx, this.transferDirection).catch(() => {});
  }

  build() {
    Column({ space: 10 }) {
      Row() {
        Text(this.transferDirection === 'sent' ? '已发送文件列表' : '已接收文件列表')
          .fontSize(16)
          .fontWeight(FontWeight.Bold)
          .fontColor($r('app.color.text_primary'))
          .layoutWeight(1)
        if (this.items.length > 0) {
          Button('清空记录', { type: ButtonType.Capsule })
            .id(`history-clear-${this.transferDirection}`)
            .fontSize(12)
            .height(28)
            .attributeModifier(pillGlass('secondary'))
            .fontColor($r('app.color.btn_secondary_text'))
            .onClick(() => { this.clearAll(); })
        }
      }
      .width('100%')

      if (this.items.length === 0) {
        Text(this.transferDirection === 'sent'
          ? '暂无已发送文件记录'
          : '暂无已接收文件记录')
          .fontSize(13)
          .fontColor($r('app.color.text_secondary'))
          .width('100%')
      } else {
        ForEach(this.items, (item: FileTransferHistoryItem) => {
          Column({ space: 6 }) {
            Row({ space: 8 }) {
              Text(this.transferDirection === 'sent' ? '已发送' : '已接收')
                .fontSize(10)
                .fontWeight(FontWeight.Medium)
                .fontColor($r('app.color.status_success_fg'))
                .backgroundColor($r('app.color.status_success_bg'))
                .padding({ left: 8, right: 8, top: 2, bottom: 2 })
                .borderRadius(999)
              Text(item.fileName)
                .fontSize(14)
                .fontWeight(FontWeight.Medium)
                .fontColor($r('app.color.text_primary'))
                .maxLines(1)
                .textOverflow({ overflow: TextOverflow.Ellipsis })
                .layoutWeight(1)
              Button('移除', { type: ButtonType.Capsule })
                .fontSize(11)
                .height(24)
                .attributeModifier(pillGlass('secondary'))
                .fontColor($r('app.color.btn_secondary_text'))
                .onClick(() => { this.removeItem(item.id); })
            }
            .width('100%')

            Text(`${formatTransferBytes(item.size)} · ${this.transferDirection === 'sent' ? '发往 ' : '来自 '}${item.deviceName} · ${formatTransferTime(item.completedAtMs)}`)
              .fontSize(12)
              .fontColor($r('app.color.text_secondary'))
              .width('100%')

            if (item.detailText.length > 0) {
              Text(item.detailText)
                .fontSize(11)
                .fontColor($r('app.color.text_muted'))
                .width('100%')
            }
          }
          .width('100%')
          .padding(12)
          .borderRadius(14)
          .backgroundColor($r('app.color.card_subtle_bg'))
          .alignItems(HorizontalAlign.Start)
        }, (item: FileTransferHistoryItem) => item.id)
      }
    }
    .width('100%')
    .padding(18)
    .backgroundColor($r('app.color.card_bg'))
    .borderRadius(22)
    .border({ width: 0.8, color: $r('app.color.card_border') })
    .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
    .alignItems(HorizontalAlign.Start)
  }
}

/**
 * 子页面 1：接收电脑分享专页（统一三段式模板：目标电脑头部 -> 接收与下载进度 -> 已接收文件列表）。
 */
@Component
export struct ReceiveShareView {
  @Prop hasPairing: boolean = false;
  @Prop targetComputerName: string = '';
  @Prop isTargetOnline: boolean = false;
  @Prop needsRepairing: boolean = false;
  @Prop pairedDeviceId: string = '';
  onGoManageDevices: () => void = () => {};
  onGoQrPair: () => void = () => {};
  @State private isDownloading: boolean = false;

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

      if (this.hasPairing) {
        Column({ space: 10 }) {
          Text('接收电脑当前分享')
            .fontSize(16)
            .fontWeight(FontWeight.Bold)
            .fontColor($r('app.color.text_primary'))
          DownloadPanel({
            deviceId: this.pairedDeviceId,
            blocked: false,
            autoFindOnAppear: true,
            working: this.isDownloading
          })
        }
        .width('100%')
        .padding(18)
        .backgroundColor($r('app.color.card_bg'))
        .borderRadius(22)
        .border({ width: 0.8, color: $r('app.color.card_border') })
        .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
        .alignItems(HorizontalAlign.Start)
      }

      FileTransferHistoryCard({ transferDirection: 'received' })
    }
    .width('100%')
    .padding(16)
    .alignItems(HorizontalAlign.Start)
  }
}

/**
 * 子页面 2：发送文件到电脑独立专页（统一三段式模板：目标电脑头部 -> 选择与上传进度 -> 已发送文件列表）。
 */
@Component
export struct SendFileView {
  @Prop hasPairing: boolean = false;
  @Prop targetComputerName: string = '';
  @Prop isTargetOnline: boolean = false;
  @Prop needsRepairing: boolean = false;
  @Prop pairedDeviceId: string = '';
  onGoManageDevices: () => void = () => {};
  onGoQrPair: () => void = () => {};
  @State private isUploading: boolean = false;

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

      if (this.hasPairing) {
        Column({ space: 10 }) {
          Text('发送文件到电脑收件箱')
            .fontSize(16)
            .fontWeight(FontWeight.Bold)
            .fontColor($r('app.color.text_primary'))
          UploadPanel({
            deviceId: this.pairedDeviceId,
            pairingBusy: false,
            working: this.isUploading
          })
        }
        .width('100%')
        .padding(18)
        .backgroundColor($r('app.color.card_bg'))
        .borderRadius(22)
        .border({ width: 0.8, color: $r('app.color.card_border') })
        .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
        .alignItems(HorizontalAlign.Start)
      }

      FileTransferHistoryCard({ transferDirection: 'sent' })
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
  @State private nearbyActionStatus: string = '';
  @State private nearbyActionFailed: boolean = false;
  @State private autoScanEnabled: boolean = true;
  @State private connectingDeviceId: string = '';
  @State private editingEndpointDeviceId: string = '';
  @State private editingEndpointInput: string = '';
  @State private savingEndpointDeviceId: string = '';
  @State private confirmingCode: boolean = false;
  private requestSeq: number = 0;
  private pollTimer: number = -1;
  private pollingInFlight: boolean = false;
  private actionStatusTimer: number = -1;
  private nearbyActionStatusTimer: number = -1;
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
    this.clearNearbyActionStatusTimer();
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
    const pairedServerIds: Set<string> = new Set<string>();
    const pairedEndpointsWithoutServerId: Set<string> = new Set<string>();
    for (let index = 0; index < this.pairedComputers.length; index++) {
      const pc = this.pairedComputers[index];
      if (!pc.needsRepairing) {
        if (pc.serverId !== undefined && pc.serverId.length > 0) {
          pairedServerIds.add(pc.serverId);
        } else {
          pairedEndpointsWithoutServerId.add(pc.endpoint);
        }
      }
    }
    if (this.pairedEndpoint.length > 0 && pairedServerIds.size === 0) {
      const endpointNeedsRepairing = this.pairedComputers.some((c: PairedComputerItem) =>
        c.endpoint === this.pairedEndpoint && c.needsRepairing);
      if (!endpointNeedsRepairing) {
        pairedEndpointsWithoutServerId.add(this.pairedEndpoint);
      }
    }
    const filtered: NearbyComputerItem[] = [];
    for (let index = 0; index < this.nearbyComputers.length; index++) {
      const item = this.nearbyComputers[index];
      const itemServerId = item.serverId !== undefined ? item.serverId : '';
      const matchedByIdentity =
        (itemServerId.length > 0 && pairedServerIds.has(itemServerId)) ||
        pairedEndpointsWithoutServerId.has(item.address + ':' + String(item.port));
      if (!item.isPaired && !matchedByIdentity) {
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
    this.showNearbyActionStatus('', false, false);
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

  private clearNearbyActionStatusTimer(): void {
    if (this.nearbyActionStatusTimer >= 0) {
      clearTimeout(this.nearbyActionStatusTimer);
      this.nearbyActionStatusTimer = -1;
    }
  }

  private showNearbyActionStatus(text: string, failed: boolean, autoDismiss: boolean = true): void {
    this.clearNearbyActionStatusTimer();
    this.nearbyActionStatus = text;
    this.nearbyActionFailed = failed;
    if (autoDismiss && text.length > 0) {
      this.nearbyActionStatusTimer = setTimeout(() => {
        this.nearbyActionStatus = '';
        this.nearbyActionFailed = false;
        this.nearbyActionStatusTimer = -1;
      }, 4500);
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
    if (this.pollingInFlight || this.confirmingCode) {
      if (this.confirmingCode && this.outgoing.active) {
        this.scheduleNextPoll();
      }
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
      let next = await pollOutgoingRequest(context, current);
      if (this.confirmingCode) {
        return;
      }
      if (!this.outgoing.active || this.outgoing.requestId !== current.requestId) {
        continuePolling = false;
        return;
      }
      if (next.active && !current.userConfirmedCode && this.outgoing.userConfirmedCode && !next.userConfirmedCode) {
        next.userConfirmedCode = true;
      }
      if (next.active && next.peerApproved && next.userConfirmedCode) {
        this.confirmingCode = true;
        this.stopPolling();
        try {
          next = await confirmOutgoingPairCode(context, next);
        } finally {
          this.confirmingCode = false;
        }
        if (!this.outgoing.active || this.outgoing.requestId !== current.requestId) {
          continuePolling = false;
          return;
        }
      }
      this.outgoing = next;
      if (!next.active) {
        continuePolling = false;
        if (!next.isError) {
          this.showNearbyActionStatus(next.statusText, false, true);
          await this.reloadPaired();
          this.onRefreshPairing();
        } else {
          this.showNearbyActionStatus(next.statusText, true, false);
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
    this.requestSeq += 1;
    const seq = this.requestSeq;
    this.showNearbyActionStatus('', false, false);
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
    if (this.requestSeq !== seq || !this.outgoing.active) {
      if (next.active && next.requestId.length > 0) {
        cancelOutgoingRequest(next);
      }
      return;
    }
    if (next.active) {
      this.outgoing = next;
      this.startPolling();
      return;
    }
    this.outgoing = emptyOutgoingState();
    this.showNearbyActionStatus(next.statusText.length > 0 ? next.statusText : '未能发起连接请求，请稍后重试。',
      next.isError, true);
  }

  private cancelWaiting(): void {
    if (this.confirmingCode) {
      return;
    }
    this.requestSeq += 1;
    this.stopPolling();
    const cancelled = cancelOutgoingRequest(this.outgoing);
    this.outgoing = cancelled;
    this.showNearbyActionStatus(cancelled.statusText, false, true);
  }

  private async confirmCodeMatch(): Promise<void> {
    if (this.confirmingCode || !this.outgoing.active || this.outgoing.userConfirmedCode) {
      return;
    }
    const context = this.hostContext();
    if (context === undefined) {
      return;
    }
    const requestId = this.outgoing.requestId;
    this.confirmingCode = true;
    if (this.outgoing.peerApproved) {
      this.stopPolling();
    }
    try {
      const next = await confirmOutgoingPairCode(context, this.outgoing);
      if (!this.outgoing.active || this.outgoing.requestId !== requestId) {
        return;
      }
      this.outgoing = next;
      if (!next.active) {
        this.stopPolling();
        this.showNearbyActionStatus(next.statusText, next.isError, !next.isError);
        await this.reloadPaired();
        this.onRefreshPairing();
      } else if (this.pollTimer < 0 && !this.pollingInFlight) {
        this.scheduleNextPoll();
      }
    } finally {
      this.confirmingCode = false;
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
    const confirm = await this.getUIContext().getPromptAction().showDialog({
      title: '删除配对并撤销授权',
      message: '确认删除该电脑配对并撤销本机授权？删除后需重新扫码或核验配对。',
      buttons: [
        { text: '取消', color: '#666666' },
        { text: '确认删除', color: '#D93026' }
      ]
    });
    if (confirm.index !== 1) {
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
        Text(item.deviceName.length > 0 ? item.deviceName : 'Windows 电脑')
          .fontSize(14)
          .fontColor($r('app.color.text_primary'))
          .fontWeight(FontWeight.Medium)
        Text(`${item.address}:${item.port}`)
          .fontSize(12)
          .fontColor($r('app.color.text_secondary'))
      }
      .alignItems(HorizontalAlign.Start)
      .layoutWeight(1)

      if (item.isPaired) {
        Text('已配对')
          .fontSize(11)
          .fontColor($r('app.color.status_success_fg'))
          .backgroundColor($r('app.color.status_success_bg'))
          .padding({ left: 8, right: 8, top: 3, bottom: 3 })
          .borderRadius(4)
      } else {
        Button('请求连接')
          .id(`nearby-request-${item.instanceId}`)
          .fontSize(12)
          .height(30)
          .attributeModifier(pillGlass(!this.outgoing.active ? 'primary' : 'disabled'))
          .fontColor('#FFFFFF')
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
          .fontSize(15)
          .fontColor($r('app.color.text_primary'))
          .fontWeight(FontWeight.Medium)
        if (item.needsRepairing && !item.isOnline) {
          Text('⚠ 需重新配对')
            .fontSize(11)
            .fontColor('#FFFFFF')
            .backgroundColor('#D97706')
            .padding({ left: 8, right: 8, top: 3, bottom: 3 })
            .borderRadius(999)
        } else {
          Text(this.connectingDeviceId === item.deviceId ? '连接中…' : (item.isOnline ? '● 在线' : '○ 离线'))
            .fontSize(11)
            .fontColor('#FFFFFF')
            .backgroundColor(this.connectingDeviceId === item.deviceId
              ? $r('app.color.brand_primary')
              : (item.isOnline ? '#1E8E3E' : '#6B7280'))
            .padding({ left: 8, right: 8, top: 3, bottom: 3 })
            .borderRadius(999)
        }
        if (item.isDefault) {
          Text('★ 默认连接设备')
            .fontSize(11)
            .fontColor($r('app.color.status_default_badge_fg'))
            .backgroundColor($r('app.color.status_default_badge_bg'))
            .padding({ left: 8, right: 8, top: 3, bottom: 3 })
            .borderRadius(999)
        }
        Blank()
      }
      .width('100%')

      Text(`端点：${item.endpoint}`)
        .fontSize(12)
        .fontColor($r('app.color.text_secondary'))
        .width('100%')
      if (item.needsRepairing && !item.isOnline) {
        Text('电脑端凭证已失效，可重新发起配对或手动删除')
          .fontSize(11)
          .fontColor($r('app.color.status_warning_fg'))
          .width('100%')
      } else {
        Text(item.isOnline ? '安全控制通道已连接' : item.lastSeenText)
          .fontSize(11)
          .fontColor($r('app.color.text_secondary'))
          .width('100%')
      }

      Flex({ wrap: FlexWrap.Wrap }) {
        if (this.pairedComputers.length > 1 && !item.isDefault) {
          Button('设为默认连接设备')
            .id(`paired-default-${item.deviceId}`)
            .fontSize(12)
            .height(30)
            .margin({ right: 8, bottom: 6 })
            .attributeModifier(pillGlass('secondary'))
            .fontColor($r('app.color.btn_secondary_text'))
            .onClick(() => { this.makeDefault(item.deviceId); })
        }
        Button(this.editingEndpointDeviceId === item.deviceId ? '收起地址' : '修改地址')
          .id('paired-edit-addr-' + item.deviceId)
          .fontSize(12)
          .height(30)
          .margin({ right: 8, bottom: 6 })
          .attributeModifier(pillGlass('secondary'))
          .fontColor($r('app.color.btn_secondary_text'))
          .onClick(() => { this.toggleEditEndpoint(item); })

        Button(this.connectingDeviceId === item.deviceId ? '连接中…' : '连接')
          .id('paired-connect-' + item.deviceId)
          .fontSize(12)
          .height(30)
          .margin({ right: 8, bottom: 6 })
          .attributeModifier(pillGlass((!item.isOnline && !item.needsRepairing && this.connectingDeviceId.length === 0)
            ? 'primary'
            : 'disabled'))
          .fontColor((!item.isOnline && !item.needsRepairing && this.connectingDeviceId.length === 0)
            ? '#FFFFFF'
            : $r('app.color.btn_disabled_text'))
          .enabled(!item.isOnline && !item.needsRepairing && this.connectingDeviceId.length === 0)
          .onClick(() => { this.connectPaired(item.deviceId); })

        Button('断开连接')
          .id('paired-disconnect-' + item.deviceId)
          .fontSize(12)
          .height(30)
          .margin({ right: 8, bottom: 6 })
          .attributeModifier(pillGlass((item.isOnline && this.connectingDeviceId.length === 0)
            ? 'secondary'
            : 'disabled'))
          .fontColor((item.isOnline && this.connectingDeviceId.length === 0)
            ? $r('app.color.btn_secondary_text')
            : $r('app.color.btn_disabled_text'))
          .enabled(item.isOnline && this.connectingDeviceId.length === 0)
          .onClick(() => { this.disconnectPaired(item.deviceId); })

        Button('删除配对并撤销授权')
          .id('paired-delete-' + item.deviceId)
          .fontSize(12)
          .height(30)
          .margin({ right: 8, bottom: 6 })
          .attributeModifier(pillGlass('dangerSoft'))
          .fontColor($r('app.color.status_danger_fg'))
          .onClick(() => { this.deletePairing(item.deviceId); })
      }
      .width('100%')

      if (this.editingEndpointDeviceId === item.deviceId) {
        Row({ space: 8 }) {
          TextInput({ text: this.editingEndpointInput, placeholder: '例如 192.168.1.20:8443' })
            .id('paired-addr-input-' + item.deviceId)
            .fontSize(12)
            .height(34)
            .fontColor($r('app.color.text_primary'))
            .backgroundColor($r('app.color.card_subtle_bg'))
            .layoutWeight(1)
            .onChange((val: string) => { this.editingEndpointInput = val; })
          Button(this.savingEndpointDeviceId === item.deviceId ? '验证中…' : '验证保存')
            .id('paired-addr-save-' + item.deviceId)
            .fontSize(12)
            .height(34)
            .attributeModifier(pillGlass(this.savingEndpointDeviceId.length === 0 ? 'primary' : 'disabled'))
            .fontColor('#FFFFFF')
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
          .fontColor(this.outgoing.isError ? $r('app.color.status_danger_fg') : $r('app.color.brand_primary'))
        Blank()
        if (this.outgoing.verificationCode.length === 0) {
          Button('取消等待')
            .id('outgoing-cancel')
            .fontSize(12)
            .height(28)
            .attributeModifier(pillGlass('secondary'))
            .fontColor($r('app.color.btn_secondary_text'))
            .onClick(() => { this.cancelWaiting(); })
        }
      }
      .width('100%')

      if (this.outgoing.verificationCode.length > 0) {
        Text('核验码')
          .fontSize(11)
          .fontColor($r('app.color.text_secondary'))
          .width('100%')
        Text(this.outgoing.verificationCode)
          .id('outgoing-verify-code')
          .fontSize(30)
          .fontWeight(FontWeight.Bold)
          .fontColor($r('app.color.brand_primary'))
          .width('100%')
        Row({ space: 8 }) {
          Button(this.confirmingCode
            ? '正在确认并建立连接…'
            : (this.outgoing.userConfirmedCode ? '已确认号码一致（等待电脑端）' : '号码一致，确认连接'))
            .id('outgoing-confirm-code')
            .fontSize(12)
            .height(32)
            .layoutWeight(1)
            .attributeModifier(pillGlass((!this.outgoing.userConfirmedCode && !this.confirmingCode) ? 'primary' : 'disabled'))
            .fontColor('#FFFFFF')
            .enabled(!this.outgoing.userConfirmedCode && !this.confirmingCode)
            .onClick(() => { this.confirmCodeMatch(); })
          Button('号码不符，取消')
            .id('outgoing-cancel-code')
            .fontSize(12)
            .height(32)
            .attributeModifier(pillGlass(!this.confirmingCode ? 'secondary' : 'disabled'))
            .fontColor($r('app.color.btn_secondary_text'))
            .enabled(!this.confirmingCode)
            .onClick(() => { this.cancelWaiting(); })
        }
        .width('100%')
      }

      Text(this.outgoing.statusText.length > 0
        ? this.outgoing.statusText
        : `请在电脑端核对核验码并点击「允许连接」。目标：${this.outgoing.targetName}（${this.outgoing.targetEndpoint}）`)
        .fontSize(12)
        .fontColor(this.outgoing.isError ? $r('app.color.status_danger_fg') : $r('app.color.text_secondary'))
        .width('100%')
    }
    .width('100%')
    .padding(12)
    .borderRadius(8)
    .backgroundColor(this.outgoing.isError ? $r('app.color.status_danger_bg') : $r('app.color.brand_soft_bg'))
  }

  build() {
    Column({ space: 12 }) {
      Column({ space: 10 }) {
        Text('附近可用电脑')
          .fontSize(16)
          .fontWeight(FontWeight.Medium)
          .fontColor($r('app.color.text_primary'))
        Row({ space: 8 }) {
          Button(this.scanning ? '正在扫描…' : '扫描附近电脑')
            .id('devices-scan-nearby')
            .layoutWeight(1)
            .attributeModifier(pillGlass(!this.scanning ? 'primary' : 'disabled'))
            .fontColor(!this.scanning ? '#FFFFFF' : $r('app.color.btn_disabled_text'))
            .enabled(!this.scanning)
            .onClick(() => { this.startScan(); })
          Button('扫码配对')
            .id('devices-pair-qr')
            .layoutWeight(1)
            .attributeModifier(pillGlass('secondary'))
            .fontColor($r('app.color.btn_secondary_text'))
            .onClick(() => this.onOpenRoute('QrPair'))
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
            .fontColor(this.scanFailed ? $r('app.color.status_danger_fg') : $r('app.color.text_secondary'))
            .width('100%')
        }
        if (this.nearbyActionStatus.length > 0) {
          Text(this.nearbyActionStatus)
            .id('devices-nearby-action-status')
            .fontSize(12)
            .fontColor(this.nearbyActionFailed ? $r('app.color.status_danger_fg') : $r('app.color.status_success_fg'))
            .width('100%')
        }
      }
      .width('100%')
      .padding(18)
      .backgroundColor($r('app.color.card_bg'))
      .borderRadius(22)
      .border({ width: 0.8, color: $r('app.color.card_border') })
      .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
      .alignItems(HorizontalAlign.Start)

      Column({ space: 10 }) {
        Text('已配对电脑')
          .fontSize(16)
          .fontWeight(FontWeight.Bold)
          .fontColor($r('app.color.text_primary'))
        if (this.pairedComputers.length > 0) {
          ForEach(this.pairedComputers, (item: PairedComputerItem) => {
            this.PairedRow(item)
          }, (item: PairedComputerItem) => item.deviceId + '|' + (item.isOnline ? '1' : '0') + '|' + (this.connectingDeviceId === item.deviceId ? '1' : '0') + '|' + (item.isDefault ? '1' : '0') + '|' + item.deviceName + '|' + item.endpoint + '|' + item.lastSeenText + '|' + String(this.pairedComputers.length) + '|' + (item.needsRepairing ? '1' : '0') + '|' + (this.editingEndpointDeviceId === item.deviceId ? '1' : '0') + '|' + (this.savingEndpointDeviceId === item.deviceId ? '1' : '0'))
        } else {
          Text('暂无已配对电脑，完成扫码或连接审批后会保存在这里')
            .id('devices-paired-empty')
            .fontSize(13)
            .fontColor($r('app.color.text_secondary'))
            .width('100%')
        }
        if (this.actionStatus.length > 0) {
          Text(this.actionStatus)
            .id('devices-action-status')
            .fontSize(12)
            .fontColor(this.actionFailed ? $r('app.color.status_danger_fg') : $r('app.color.status_success_fg'))
            .width('100%')
        }
      }
      .width('100%')
      .padding(18)
      .backgroundColor($r('app.color.card_bg'))
      .borderRadius(22)
      .border({ width: 0.8, color: $r('app.color.card_border') })
      .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
      .alignItems(HorizontalAlign.Start)
    }
    .width('100%')
    .padding(16)
    .alignItems(HorizontalAlign.Start)
  }
}

/**
 * 「传输」主页：顶部统一展示目标电脑名称与在线状态，下方 4 张业务入口卡片格式与按钮视觉 100% 统一。
 */
@Component
export struct TransfersTabView {
  @Prop hasPairing: boolean = false;
  @Prop targetComputerName: string = '';
  @Prop isTargetOnline: boolean = false;
  @Prop needsRepairing: boolean = false;
  @Prop shareStatus: ScreenShareStatus = 'idle';
  @Prop pendingMessageCount: number = 0;
  onOpenRoute: (route: string) => void = () => {};
  onGoDevicesTab: () => void = () => {};
  onCameraQuickSend: () => void = () => {};

  @Builder
  ServiceTile(
    title: string,
    subtitle: string,
    iconName: string,
    badgeText: string,
    badgeIsSuccess: boolean,
    tileId: string,
    route: string
  ) {
    Column({ space: 12 }) {
      Row() {
        Stack({ alignContent: Alignment.Center }) {
          HarmonyIcon({
            name: iconName,
            iconSize: 22,
            iconColor: $r('app.color.brand_primary'),
            strokeWidthValue: 1.9
          })
        }
        .width(44)
        .height(44)
        .borderRadius(14)
        .backgroundColor($r('app.color.icon_tile_bg'))
        Blank()
        if (badgeText.length > 0) {
          Text(badgeText)
            .fontSize(10)
            .fontWeight(FontWeight.Medium)
            .fontColor(badgeIsSuccess ? $r('app.color.status_success_fg') : $r('app.color.brand_primary'))
            .backgroundColor(badgeIsSuccess ? $r('app.color.status_success_bg') : $r('app.color.brand_soft_bg'))
            .padding({ left: 8, right: 8, top: 3, bottom: 3 })
            .borderRadius(999)
        }
      }
      .width('100%')

      Column({ space: 3 }) {
        Text(title)
          .fontSize(16)
          .fontWeight(FontWeight.Bold)
          .fontColor($r('app.color.text_primary'))
          .width('100%')
        Text(subtitle)
          .fontSize(12)
          .fontColor($r('app.color.text_secondary'))
          .width('100%')
      }
      .width('100%')
      .alignItems(HorizontalAlign.Start)
    }
    .id(tileId)
    .layoutWeight(1)
    .height(136)
    .padding(16)
    .borderRadius(22)
    .backgroundColor($r('app.color.card_bg'))
    .border({ width: 0.8, color: $r('app.color.card_border') })
    .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
    .justifyContent(FlexAlign.SpaceBetween)
    .alignItems(HorizontalAlign.Start)
    .onClick(() => this.onOpenRoute(route))
  }

  build() {
    Column({ space: 14 }) {
      TargetComputerHeaderCard({
        hasPairing: this.hasPairing,
        computerName: this.targetComputerName,
        isOnline: this.isTargetOnline,
        needsRepairing: this.needsRepairing,
        showManageAction: true,
        onGoManageDevices: () => this.onGoDevicesTab(),
        onGoQrPair: () => this.onOpenRoute('QrPair')
      })

      // HarmonyOS 经典 2×2 万能服务卡片网格
      Row({ space: 12 }) {
        this.ServiceTile(
          '接收分享',
          '电脑 → 手机',
          'download',
          '',
          false,
          'transfers-receive-share',
          'ReceiveShare'
        )
        this.ServiceTile(
          '发送文件',
          '手机 → 电脑',
          'upload',
          '',
          false,
          'transfers-send-file',
          'SendFile'
        )
      }
      .width('100%')

      Row({ space: 12 }) {
        this.ServiceTile(
          '文本剪贴板',
          '双向直传',
          'message',
          this.pendingMessageCount > 0 ? `待发 ${this.pendingMessageCount}` : '',
          false,
          'open-send-confirm',
          'SendConfirm'
        )
        this.ServiceTile(
          '共享屏幕',
          '低延迟无声',
          'screen',
          (this.shareStatus === 'streaming' || this.shareStatus === 'connecting' || this.shareStatus === 'awaitingConsent')
            ? '投屏中'
            : '',
          true,
          'open-screen-share',
          'ScreenShare'
        )
      }
      .width('100%')

      // 3×2 万能服务卡片网格：新增「拍照直传」与「遥控触控」整齐对称
      Row({ space: 12 }) {
        Column({ space: 12 }) {
          Row() {
            Stack({ alignContent: Alignment.Center }) {
              HarmonyIcon({
                name: 'camera',
                iconSize: 22,
                iconColor: $r('app.color.brand_primary'),
                strokeWidthValue: 1.9
              })
            }
            .width(44)
            .height(44)
            .borderRadius(14)
            .backgroundColor($r('app.color.icon_tile_bg'))
            Blank()
            Text('拍完即发')
              .fontSize(10)
              .fontWeight(FontWeight.Medium)
              .fontColor($r('app.color.brand_primary'))
              .backgroundColor($r('app.color.brand_soft_bg'))
              .padding({ left: 8, right: 8, top: 3, bottom: 3 })
              .borderRadius(999)
          }
          .width('100%')

          Column({ space: 3 }) {
            Text('拍照直传')
              .fontSize(16)
              .fontWeight(FontWeight.Bold)
              .fontColor($r('app.color.text_primary'))
              .width('100%')
            Text('拍白板 / 文档直发')
              .fontSize(12)
              .fontColor($r('app.color.text_secondary'))
              .width('100%')
          }
          .width('100%')
          .alignItems(HorizontalAlign.Start)
        }
        .id('transfers-camera-send')
        .layoutWeight(1)
        .height(136)
        .padding(16)
        .borderRadius(22)
        .backgroundColor($r('app.color.card_bg'))
        .border({ width: 0.8, color: $r('app.color.card_border') })
        .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
        .justifyContent(FlexAlign.SpaceBetween)
        .alignItems(HorizontalAlign.Start)
        .onClick(() => this.onCameraQuickSend())

        this.ServiceTile(
          '遥控触控',
          '触控板 · PPT 翻页',
          'remote',
          '',
          false,
          'transfers-remote-control',
          'RemoteControl'
        )
      }
      .width('100%')
    }
    .width('100%')
    .padding(16)
    .alignItems(HorizontalAlign.Start)
  }
}

@Component
export struct DeviceDetailView {
  @Prop hasPairing: boolean = false;
  @Prop targetComputerName: string = '';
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
            .fontColor($r('app.color.text_primary'))
          Text('当前没有已保存的配对电脑。请在电脑端打开鸿窗互联生成配对二维码，然后使用手机扫码完成配对。')
            .fontSize(13)
            .fontColor($r('app.color.text_secondary'))
          Button('去扫码配对')
            .width('100%')
            .attributeModifier(pillGlass('primary'))
            .fontColor('#FFFFFF')
            .onClick(() => this.onOpenRoute('QrPair'))
        }
        .width('100%')
        .padding(16)
        .backgroundColor($r('app.color.card_bg'))
        .borderRadius(12)
        .alignItems(HorizontalAlign.Start)
      } else {
        Column({ space: 10 }) {
          Text(this.targetComputerName.length > 0 ? this.targetComputerName : 'Windows 电脑')
            .fontSize(18)
            .fontWeight(FontWeight.Medium)
            .fontColor($r('app.color.text_primary'))
          Text(`端点：${this.pairedEndpoint}`)
            .fontSize(13)
            .fontColor($r('app.color.text_secondary'))
          Button('发送文件到电脑')
            .width('100%')
            .attributeModifier(pillGlass('primary'))
            .fontColor('#FFFFFF')
            .onClick(() => this.onOpenRoute('SendFile'))
          Button('接收电脑分享')
            .width('100%')
            .attributeModifier(pillGlass('secondary'))
            .fontColor($r('app.color.btn_secondary_text'))
            .onClick(() => this.onOpenRoute('ReceiveShare'))
          Button('扫码配对新电脑')
            .width('100%')
            .attributeModifier(pillGlass('secondary'))
            .fontColor($r('app.color.btn_secondary_text'))
            .onClick(() => this.onOpenRoute('QrPair'))
        }
        .width('100%')
        .padding(16)
        .backgroundColor($r('app.color.card_bg'))
        .borderRadius(12)
        .alignItems(HorizontalAlign.Start)
      }
    }
    .width('100%')
    .padding(16)
    .alignItems(HorizontalAlign.Start)
  }
}
