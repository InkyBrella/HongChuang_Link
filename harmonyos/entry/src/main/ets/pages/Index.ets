import { pasteboard } from '@kit.BasicServicesKit';
import { common } from '@kit.AbilityKit';
import {
  createDefaultNotifications,
  NotificationSourceItem,
  ScreenShareStatus,
  SendDraft
} from '../model/FrontendModels';
import { ScreenShareView } from '../components/PairingAndShareViews';
import { SendConfirmView, SettingsPrivacyView } from '../components/SendAndSettingsViews';
import { DeviceDetailView, DevicesTabView, ReceiveShareView, TransfersTabView } from '../components/TabsAndDetailViews';
import { DiagnosticsView } from '../diagnostics/DiagnosticsView';
import { loadPairingSummary, SavedPairingSummary } from '../pairing/PairingAsset';
import {
  ConnectionNoticeKind,
  resumeControlOnForeground,
  stopDiscoveryResponder,
  subscribeConnectionNotices,
  subscribeControlEvents,
  syncDiscoveryResponder,
  suspendControlForBackground,
  unsubscribeConnectionNotices,
  unsubscribeControlEvents
} from '../services/DiscoveryUiBridge';

@Entry
@Component
struct Index {
  @State private navStack: NavPathStack = new NavPathStack();
  @State private currentTab: number = 0;
  @State private draft: SendDraft = {
    kind: 'empty',
    title: '',
    content: '',
    sizeText: '',
    sourceLabel: '',
    sendStatus: 'empty',
    statusMessage: ''
  };
  @State private shareStatus: ScreenShareStatus = 'idle';
  @State private shareReason: string = '';
  @State private notifications: NotificationSourceItem[] = [];
  @State private savedPairing: SavedPairingSummary | undefined = undefined;
  @State private loadingPairing: boolean = false;
  @State private noticeVisible: boolean = false;
  @State private noticeMessage: string = '';
  @State private noticeKind: ConnectionNoticeKind = 'online_manual';
  private noticeHideTimer: number = -1;

  aboutToAppear(): void {
    this.notifications = createDefaultNotifications();
    this.controlEventHandler = () => { this.refreshSavedPairing(); };
    this.connectionNoticeHandler = (kind: ConnectionNoticeKind, message: string) => {
      this.showConnectionNotice(kind, message);
    };
    this.refreshSavedPairing();
    subscribeControlEvents(this.controlEventHandler);
    subscribeConnectionNotices(this.connectionNoticeHandler);
    this.triggerAutoConnect();
  }

  onPageShow(): void {
    this.refreshSavedPairing();
    this.triggerAutoConnect();
  }

  onPageHide(): void {
    stopDiscoveryResponder();
    suspendControlForBackground();
  }

  aboutToDisappear(): void {
    unsubscribeControlEvents(this.controlEventHandler);
    unsubscribeConnectionNotices(this.connectionNoticeHandler);
    stopDiscoveryResponder();
    if (this.noticeHideTimer >= 0) {
      clearTimeout(this.noticeHideTimer);
      this.noticeHideTimer = -1;
    }
  }

  private controlEventHandler: () => void = () => {};
  private connectionNoticeHandler: (kind: ConnectionNoticeKind, message: string) => void =
    (kind: ConnectionNoticeKind, message: string) => {};

  private showConnectionNotice(kind: ConnectionNoticeKind, message: string): void {
    this.noticeKind = kind;
    this.noticeMessage = message;
    this.noticeVisible = true;
    this.getUIContext().getPromptAction().showToast({ message: message, duration: 2800 });
    this.refreshSavedPairing();
    if (this.noticeHideTimer >= 0) {
      clearTimeout(this.noticeHideTimer);
      this.noticeHideTimer = -1;
    }
    this.noticeHideTimer = setTimeout(() => {
      this.noticeVisible = false;
      this.noticeHideTimer = -1;
    }, 5000);
  }

  private dismissConnectionNotice(): void {
    this.noticeVisible = false;
    if (this.noticeHideTimer >= 0) {
      clearTimeout(this.noticeHideTimer);
      this.noticeHideTimer = -1;
    }
  }

  private noticeColor(): string {
    if (this.noticeKind === 'revoked') {
      return '#D93026';
    }
    if (this.noticeKind === 'offline') {
      return '#5B6B82';
    }
    return '#15803D';
  }

  private noticeBackground(): string {
    if (this.noticeKind === 'revoked') {
      return '#FDE8E4';
    }
    if (this.noticeKind === 'offline') {
      return '#EEF2F7';
    }
    return '#E8F8EC';
  }

  private hostContext(): common.Context | undefined {
    return this.getUIContext().getHostContext();
  }

  private triggerAutoConnect(): void {
    const context = this.hostContext();
    if (context === undefined) {
      return;
    }
    resumeControlOnForeground(context).catch(() => {
    });
    syncDiscoveryResponder(context).catch(() => {
    });
  }

  private async refreshSavedPairing(): Promise<void> {
    if (this.loadingPairing) {
      return;
    }
    this.loadingPairing = true;
    try {
      this.savedPairing = await loadPairingSummary();
    } catch (_) {
      this.savedPairing = undefined;
    } finally {
      this.loadingPairing = false;
    }
  }

  private pairedEndpoint(): string {
    return this.savedPairing !== undefined ? `${this.savedPairing.address}:${this.savedPairing.port}` : '';
  }

  private pairedDeviceId(): string {
    return this.savedPairing !== undefined ? this.savedPairing.deviceId : '';
  }

  private openRoute(route: string): void {
    if (route === 'ScanConfirm') {
      this.navStack.pushPathByName('PairAndUpload', '');
      return;
    }
    this.navStack.pushPathByName(route, '');
  }

  private async handlePasteSuccess(): Promise<void> {
    try {
      const sysBoard = pasteboard.getSystemPasteboard();
      const data = await sysBoard.getData();
      const text = data.getPrimaryText() ?? '';
      if (text.trim().length > 0) {
        this.draft = {
          kind: 'text',
          title: '剪贴板文本',
          content: text,
          sizeText: `${text.length} 字符`,
          sourceLabel: '系统剪贴板',
          sendStatus: 'ready',
          statusMessage: '已读取剪贴板草稿，请核对内容后点「确认发送」。'
        };
      } else {
        this.draft = {
          kind: this.draft.kind,
          title: this.draft.title,
          content: this.draft.content,
          sizeText: this.draft.sizeText,
          sourceLabel: this.draft.sourceLabel,
          sendStatus: 'empty',
          statusMessage: '剪贴板为空，可直接在下方手工输入草稿。'
        };
      }
    } catch (_) {
      this.draft = {
        kind: this.draft.kind,
        title: this.draft.title,
        content: this.draft.content,
        sizeText: this.draft.sizeText,
        sourceLabel: this.draft.sourceLabel,
        sendStatus: 'empty',
        statusMessage: '未能读取剪贴板，可直接在下方手工输入草稿。'
      };
    }
  }

  private handleSendDraft(): void {
    if (this.draft.content.trim().length === 0) {
      this.draft.sendStatus = 'empty';
      this.draft.statusMessage = '草稿为空，请先粘贴或手工输入内容。';
      return;
    }
    if (this.savedPairing === undefined) {
      this.draft.sendStatus = 'failed';
      this.draft.statusMessage = '尚未配对电脑，请先完成扫码配对。';
      return;
    }
    this.draft.statusMessage = '文本与链接直传协议将在 M2 阶段接入；当前传输文件请使用「配对与发送文件」入口。';
  }

  private routeTitle(name: string): string {
    if (name === 'PairAndUpload') {
      return '配对与文件互传';
    }
    if (name === 'ReceiveShare') {
      return '接收电脑分享';
    }
    if (name === 'DeviceDetail') {
      return '设备详情';
    }
    if (name === 'SendConfirm') {
      return '发送确认';
    }
    if (name === 'ScreenShare') {
      return '共享屏幕';
    }
    if (name === 'Settings') {
      return '设置与隐私';
    }
    return '开发诊断（M0 探针）';
  }

  @Builder
  TabBuilder(title: string, idx: number, testId: string) {
    Column({ space: 4 }) {
      Text(title)
        .fontSize(15)
        .fontWeight(this.currentTab === idx ? FontWeight.Bold : FontWeight.Normal)
        .fontColor(this.currentTab === idx ? '#0A59F7' : '#5B6777')
    }
    .id(testId)
    .width('100%')
    .height('100%')
    .justifyContent(FlexAlign.Center)
  }

  @Builder
  PageRouter(name: string) {
    NavDestination() {
      if (name === 'Diagnostics' || name === 'PairAndUpload') {
        DiagnosticsView({ pairingOnly: name === 'PairAndUpload' })
      } else {
        Scroll() {
          if (name === 'ReceiveShare') {
            ReceiveShareView({
              hasPairing: this.savedPairing !== undefined,
              pairedEndpoint: this.pairedEndpoint(),
              pairedDeviceId: this.pairedDeviceId(),
              onOpenPair: () => { this.openRoute('PairAndUpload'); },
              onRefreshPairing: () => { this.refreshSavedPairing(); }
            })
          } else if (name === 'DeviceDetail') {
            DeviceDetailView({
              hasPairing: this.savedPairing !== undefined,
              pairedEndpoint: this.pairedEndpoint(),
              pairedDeviceId: this.pairedDeviceId(),
              onOpenRoute: (r: string) => { this.openRoute(r); }
            })
          } else if (name === 'SendConfirm') {
            SendConfirmView({
              draft: $draft,
              hasPairing: this.savedPairing !== undefined,
              pairedEndpoint: this.pairedEndpoint(),
              onPasteSuccess: () => { this.handlePasteSuccess(); },
              onPasteDeny: () => {
                this.draft.statusMessage = '粘贴授权未通过，未读取剪贴板；可直接在下方手工输入草稿。';
              },
              onSendDraft: () => { this.handleSendDraft(); },
              onClearDraft: () => {
                this.draft = {
                  kind: 'empty', title: '', content: '', sizeText: '', sourceLabel: '',
                  sendStatus: 'empty', statusMessage: '草稿已清空。'
                };
              }
            })
          } else if (name === 'ScreenShare') {
            ScreenShareView({
              hasPairing: this.savedPairing !== undefined,
              pairedEndpoint: this.pairedEndpoint(),
              shareStatus: this.shareStatus,
              shareReason: this.shareReason,
              onRequestShare: () => {
                this.shareReason = '无声屏幕采集与媒体推流通道将在 M3 阶段接入。';
              },
              onStopShare: () => {
                this.shareStatus = 'stopped';
                this.shareReason = '已停止屏幕共享。';
              }
            })
          } else if (name === 'Settings') {
            SettingsPrivacyView({
              hasPairing: this.savedPairing !== undefined,
              pairedEndpoint: this.pairedEndpoint(),
              pairedDeviceId: this.pairedDeviceId(),
              notifications: $notifications,
              onOpenPair: () => { this.openRoute('PairAndUpload'); },
              onOpenDiagnostics: () => { this.openRoute('Diagnostics'); }
            })
          }
        }
        .width('100%')
        .height('100%')
        .align(Alignment.Top)
      }
    }
    .title(this.routeTitle(name))
    .backgroundColor('#F5F7FB')
    .onShown(() => { this.refreshSavedPairing(); })
  }

  build() {
    Navigation(this.navStack) {
      Column({ space: 8 }) {
        Row({ space: 8 }) {
          Image($r('app.media.app_icon'))
            .width(28)
            .height(28)
            .objectFit(ImageFit.Contain)
            .draggable(false)
          Text('鸿窗互联')
            .fontSize(22)
            .fontWeight(FontWeight.Bold)
            .fontColor('#182431')
          Blank()
          Button('设置')
            .id('open-settings')
            .fontSize(12)
            .height(30)
            .backgroundColor('#E6E8EB')
            .fontColor('#182431')
            .onClick(() => { this.openRoute('Settings'); })
        }
        .width('100%')
        .padding({ left: 16, right: 16, top: 12 })

        if (this.noticeVisible) {
          Column() {
            Row({ space: 10 }) {
              Text(this.noticeMessage)
                .id('connection-notice-text')
                .fontSize(13)
                .fontColor(this.noticeColor())
                .fontWeight(FontWeight.Medium)
                .layoutWeight(1)
              Button('关闭')
                .id('connection-notice-dismiss')
                .fontSize(12)
                .height(26)
                .backgroundColor('#FFFFFF')
                .fontColor(this.noticeColor())
                .onClick(() => { this.dismissConnectionNotice(); })
            }
            .id('connection-notice-banner')
            .width('100%')
            .padding({ left: 14, right: 12, top: 10, bottom: 10 })
            .borderRadius(10)
            .backgroundColor(this.noticeBackground())
            .border({ width: 1, color: this.noticeColor() })
          }
          .width('100%')
          .padding({ left: 16, right: 16, top: 4 })
        }

        Tabs({ barPosition: BarPosition.End, index: this.currentTab }) {
          TabContent() {
            Scroll() {
              DevicesTabView({
                hasPairing: this.savedPairing !== undefined,
                pairedEndpoint: this.pairedEndpoint(),
                pairedDeviceId: this.pairedDeviceId(),
                onOpenRoute: (r: string) => { this.openRoute(r); },
                onRefreshPairing: () => { this.refreshSavedPairing(); }
              })
            }
            .width('100%')
            .height('100%')
            .align(Alignment.Top)
          }
          .tabBar(this.TabBuilder('设备', 0, 'tab-devices'))

          TabContent() {
            Scroll() {
              TransfersTabView({
                hasPairing: this.savedPairing !== undefined,
                pairedEndpoint: this.pairedEndpoint(),
                onOpenRoute: (r: string) => { this.openRoute(r); }
              })
            }
            .width('100%')
            .height('100%')
            .align(Alignment.Top)
          }
          .tabBar(this.TabBuilder('传输', 1, 'tab-transfers'))
        }
        .layoutWeight(1)
        .onChange((idx: number) => {
          this.currentTab = idx;
          if (idx === 0) {
            this.refreshSavedPairing();
          }
        })
      }
      .width('100%')
      .height('100%')
      .backgroundColor('#F5F7FB')
    }
    .mode(NavigationMode.Stack)
    .hideTitleBar(true)
    .onNavBarStateChange((isVisible: boolean) => { if (isVisible) { this.refreshSavedPairing(); } })
    .navDestination(this.PageRouter)
  }
}
