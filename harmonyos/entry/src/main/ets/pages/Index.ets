/**
 * @file 应用主页面：状态编排、配对与目标电脑信息聚合、底部 5 秒模态跳转弹窗与统一导航路由。
 */
import { pasteboard } from '@kit.BasicServicesKit';
import { common } from '@kit.AbilityKit';
import { ScreenShareStatus, SendDraft } from '../model/FrontendModels';
import { HarmonyIcon } from '../components/HarmonyIcons';
import {
  FloatingTabsModifier,
  isImmersiveGlassSupported,
  pillGlass
} from '../components/ImmersiveGlass';
import { QrPairView, ScreenShareView } from '../components/PairingAndShareViews';
import { RemoteControlView } from '../components/RemoteControlView';
import { SendConfirmView, SettingsPrivacyView } from '../components/SendAndSettingsViews';
import {
  DeviceDetailView,
  DevicesTabView,
  ReceiveShareView,
  SendFileView,
  TransfersTabView
} from '../components/TabsAndDetailViews';
import { DiagnosticsView } from '../diagnostics/DiagnosticsView';
import {
  loadPairingSummary,
  loadStoredPairing,
  loadStoredPairingByDevice,
  SavedPairingSummary
} from '../pairing/PairingAsset';
import {
  classifyTextOrLink,
  clearInboundComputerMessages,
  clearPendingMessages,
  clearSentComputerMessages,
  flushPendingMessages,
  InboundComputerMessage,
  loadInboundComputerMessages,
  loadPendingMessages,
  loadSentComputerMessages,
  sendOrQueueMessage,
  SentComputerMessage,
  subscribeMessageQueueChanged,
  unsubscribeMessageQueueChanged,
  utf8ByteLength
} from '../messages/MessageClient';
import {
  consumePendingIncomingShare,
  consumePendingQuickAction,
  IncomingSharePayload,
  QuickActionListener,
  subscribeAbilityForeground,
  subscribeIncomingShare,
  subscribeQuickAction,
  subscribeWindowFocusActive,
  unsubscribeAbilityForeground,
  unsubscribeIncomingShare,
  unsubscribeQuickAction,
  unsubscribeWindowFocusActive
} from '../services/SystemShareBridge';
import { capturePhotoForUpload } from '../services/CameraShareService';
import { peekBackgroundKeepAliveEnabled } from '../discovery/DeviceSettingsStore';
import { syncWidgetCards } from '../services/FormSyncService';
import {
  ActionModalPrompt,
  clearForegroundClipboardTimers,
  ClipboardToastCallback,
  confirmForegroundClipboardQuickSend,
  ConnectionNoticeKind,
  dismissActionModalPrompt,
  dismissForegroundClipboardPrompt,
  ForegroundClipboardPrompt,
  getComputerClockSync,
  markAppPasteboardWrite,
  resolvePrimaryTargetComputer,
  resumeControlOnForeground,
  scheduleForegroundClipboardCheck,
  stopDiscoveryResponder,
  subscribeActionModalPrompt,
  subscribeClipboardToast,
  subscribeConnectionNotices,
  subscribeControlEvents,
  subscribeForegroundClipboardPrompt,
  syncDiscoveryResponder,
  suspendControlForBackground,
  TargetComputerSummary,
  unsubscribeActionModalPrompt,
  unsubscribeClipboardToast,
  unsubscribeConnectionNotices,
  unsubscribeControlEvents,
  unsubscribeForegroundClipboardPrompt
} from '../services/DiscoveryUiBridge';
import { enqueueIncomingUploadUris } from '../upload/UploadPanel';
import {
  ScreenSessionUiState,
  ScreenShareSessionManager,
  ScreenStateListener
} from '../media/ScreenShareSession';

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
  @State private savedPairing: SavedPairingSummary | undefined = undefined;
  @State private targetComputer: TargetComputerSummary = {
    hasPairing: false,
    deviceId: '',
    deviceName: '',
    endpoint: '',
    isOnline: false,
    isDefault: false,
    needsRepairing: false
  };
  @State private loadingPairing: boolean = false;
  private refreshPairingPending: boolean = false;
  @State private pendingMessageCount: number = 0;
  @State private inboundMessages: InboundComputerMessage[] = [];
  @State private sentMessages: SentComputerMessage[] = [];
  @State private clockSyncText: string = '';
  @State private remoteScrollLocked: boolean = false;
  private handlingShareFile: boolean = false;

  private controlEventHandler: () => void = () => {};
  private connectionNoticeHandler: (kind: ConnectionNoticeKind, message: string) => void =
    (_kind: ConnectionNoticeKind, _message: string) => {};
  private messageQueueHandler: () => void = () => {};
  private incomingShareHandler: (payload: IncomingSharePayload) => void =
    (_payload: IncomingSharePayload) => {};
  private abilityForegroundHandler: () => void = () => {};
  private screenStateListener: ScreenStateListener = (_state: ScreenSessionUiState) => {};

  @State private clipboardPrompt: ForegroundClipboardPrompt = {
    visible: false,
    targetDeviceId: '',
    targetDeviceName: '',
    changeCount: 0
  };
  private clipboardPromptHandler: (prompt: ForegroundClipboardPrompt) => void =
    (_prompt: ForegroundClipboardPrompt) => {};
  @State private clipboardCountdownSec: number = 5;
  private clipboardCountdownTimer: number = -1;

  @State private actionModal: ActionModalPrompt = {
    visible: false,
    title: '',
    detail: '',
    confirmLabel: '',
    targetRoute: 'ReceiveShare'
  };
  private actionModalHandler: (prompt: ActionModalPrompt) => void =
    (_prompt: ActionModalPrompt) => {};
  @State private actionModalCountdownSec: number = 5;
  private actionModalTimer: number = -1;

  @State private isDebug: boolean = false;
  @State private liquidGlassActive: boolean = false;
  @StorageProp('topSafeInsetVp') private topSafeInsetVp: number = 0;
  @StorageProp('bottomSafeInsetVp') private bottomSafeInsetVp: number = 0;
  private readonly floatingTabsModifier: FloatingTabsModifier = new FloatingTabsModifier();
  private readonly tabsController: TabsController = new TabsController();
  private clipboardToastHandler: ClipboardToastCallback = (_msg: string) => {};
  private windowFocusHandler: () => void = () => {};
  private quickActionHandler: QuickActionListener = (_action: string) => {};

  aboutToAppear(): void {
    this.liquidGlassActive = isImmersiveGlassSupported();
    try {
      const initCtx = this.hostContext();
      this.isDebug = initCtx !== undefined && initCtx.applicationInfo.debug === true;
    } catch (_) {
      this.isDebug = false;
    }
    this.controlEventHandler = () => {
      this.refreshSavedPairing();
      this.refreshMessageState();
    };
    this.connectionNoticeHandler = (_kind: ConnectionNoticeKind, message: string) => {
      this.showSimpleToastNotice(message);
    };
    this.messageQueueHandler = () => {
      this.refreshMessageState();
    };
    this.incomingShareHandler = (payload: IncomingSharePayload) => {
      this.handleIncomingShare(payload);
    };
    this.quickActionHandler = (action: string) => {
      this.handleQuickAction(action);
    };
    this.abilityForegroundHandler = () => {
      this.refreshSavedPairing();
      this.triggerAutoConnect();
      this.refreshMessageState();
      const pendingShare = consumePendingIncomingShare();
      if (pendingShare !== undefined) {
        this.handleIncomingShare(pendingShare);
      }
      const pendingAction = consumePendingQuickAction();
      if (pendingAction !== undefined) {
        this.handleQuickAction(pendingAction);
      }
      const fgCtx = this.hostContext();
      if (fgCtx !== undefined) {
        scheduleForegroundClipboardCheck(fgCtx);
      }
    };
    this.clipboardPromptHandler = (prompt: ForegroundClipboardPrompt) => {
      this.clipboardPrompt = prompt;
      if (prompt.visible) {
        this.startClipboardCountdown();
      } else {
        this.clearClipboardCountdownTimer();
      }
    };
    this.actionModalHandler = (prompt: ActionModalPrompt) => {
      if (!prompt.visible) {
        this.clearActionModalTimer();
        this.actionModal = prompt;
        return;
      }
      const topRoute = this.currentTopRoute();
      if ((prompt.targetRoute === 'ReceiveShare' && topRoute === 'ReceiveShare') ||
        (prompt.targetRoute === 'SendConfirm' && topRoute === 'SendConfirm') ||
        (prompt.targetRoute === 'DevicesTab' && topRoute.length === 0 && this.currentTab === 0)) {
        // 用户已处于目标页面，仅弹轻量非模态提示，不遮挡当前操作。
        this.getUIContext().getPromptAction().showToast({ message: prompt.title, duration: 2500 });
        dismissActionModalPrompt();
        return;
      }
      this.actionModal = prompt;
      this.startActionModalCountdown();
    };
    this.clipboardToastHandler = (message: string) => {
      this.getUIContext().getPromptAction().showToast({ message: message, duration: 2500 });
    };
    this.windowFocusHandler = () => {
      const focusCtx = this.hostContext();
      if (focusCtx !== undefined) {
        scheduleForegroundClipboardCheck(focusCtx);
      }
    };
    this.refreshSavedPairing();
    this.screenStateListener = (state: ScreenSessionUiState) => {
      this.shareStatus = state.phase;
      this.shareReason = state.statusText;
    };
    const initialScreenState: ScreenSessionUiState = ScreenShareSessionManager.shared().getState();
    this.shareStatus = initialScreenState.phase;
    this.shareReason = initialScreenState.statusText;
    ScreenShareSessionManager.shared().addStateListener(this.screenStateListener);
    subscribeControlEvents(this.controlEventHandler);
    subscribeConnectionNotices(this.connectionNoticeHandler);
    subscribeMessageQueueChanged(this.messageQueueHandler);
    subscribeIncomingShare(this.incomingShareHandler);
    subscribeQuickAction(this.quickActionHandler);
    subscribeAbilityForeground(this.abilityForegroundHandler);
    subscribeForegroundClipboardPrompt(this.clipboardPromptHandler);
    subscribeActionModalPrompt(this.actionModalHandler);
    subscribeClipboardToast(this.clipboardToastHandler);
    subscribeWindowFocusActive(this.windowFocusHandler);
    this.triggerAutoConnect();
    this.refreshMessageState();
    const initialShare = consumePendingIncomingShare();
    if (initialShare !== undefined) {
      this.handleIncomingShare(initialShare);
    }
    const initialQuickAction = consumePendingQuickAction();
    if (initialQuickAction !== undefined) {
      this.handleQuickAction(initialQuickAction);
    }
  }

  onPageShow(): void {
    this.refreshSavedPairing();
    this.triggerAutoConnect();
  }

  onPageHide(): void {
    stopDiscoveryResponder();
    suspendControlForBackground();
    this.remoteScrollLocked = false;
    this.clearClipboardCountdownTimer();
    this.clearActionModalTimer();
  }

  aboutToDisappear(): void {
    this.remoteScrollLocked = false;
    clearForegroundClipboardTimers();
    unsubscribeControlEvents(this.controlEventHandler);
    ScreenShareSessionManager.shared().removeStateListener(this.screenStateListener);
    unsubscribeConnectionNotices(this.connectionNoticeHandler);
    unsubscribeMessageQueueChanged(this.messageQueueHandler);
    unsubscribeIncomingShare(this.incomingShareHandler);
    unsubscribeQuickAction(this.quickActionHandler);
    unsubscribeAbilityForeground(this.abilityForegroundHandler);
    unsubscribeForegroundClipboardPrompt(this.clipboardPromptHandler);
    unsubscribeActionModalPrompt(this.actionModalHandler);
    unsubscribeClipboardToast(this.clipboardToastHandler);
    this.clearClipboardCountdownTimer();
    this.clearActionModalTimer();
    unsubscribeWindowFocusActive(this.windowFocusHandler);
    stopDiscoveryResponder(true);
  }

  private currentTopRoute(): string {
    const names = this.navStack.getAllPathName();
    return names.length > 0 ? names[names.length - 1] : '';
  }

  private clearClipboardCountdownTimer(): void {
    if (this.clipboardCountdownTimer >= 0) {
      clearInterval(this.clipboardCountdownTimer);
      this.clipboardCountdownTimer = -1;
    }
  }

  private cancelClipboardModal(): void {
    const count: number = this.clipboardPrompt.changeCount;
    this.clearClipboardCountdownTimer();
    this.clipboardPrompt = { visible: false, targetDeviceId: '', targetDeviceName: '', changeCount: 0 };
    const ctx = this.hostContext();
    if (ctx !== undefined) {
      dismissForegroundClipboardPrompt(ctx, count).catch(() => {});
    }
  }

  private startClipboardCountdown(): void {
    this.clearClipboardCountdownTimer();
    this.clipboardCountdownSec = 5;
    this.clipboardCountdownTimer = setInterval(() => {
      if (!this.clipboardPrompt.visible) {
        this.clearClipboardCountdownTimer();
        return;
      }
      if (this.clipboardCountdownSec <= 1) {
        this.cancelClipboardModal();
        return;
      }
      this.clipboardCountdownSec -= 1;
    }, 1000);
  }

  private clearActionModalTimer(): void {
    if (this.actionModalTimer >= 0) {
      clearInterval(this.actionModalTimer);
      this.actionModalTimer = -1;
    }
  }

  private cancelActionModal(): void {
    this.clearActionModalTimer();
    dismissActionModalPrompt();
  }

  private confirmActionModalJump(): void {
    const target = this.actionModal.targetRoute;
    this.clearActionModalTimer();
    dismissActionModalPrompt();
    if (target === 'DevicesTab') {
      this.goManageDevicesTab();
      return;
    }
    this.openRoute(target);
  }

  private startActionModalCountdown(): void {
    this.clearActionModalTimer();
    this.actionModalCountdownSec = 5;
    this.actionModalTimer = setInterval(() => {
      if (!this.actionModal.visible) {
        this.clearActionModalTimer();
        return;
      }
      if (this.actionModalCountdownSec <= 1) {
        this.cancelActionModal();
        return;
      }
      this.actionModalCountdownSec -= 1;
    }, 1000);
  }

  private showSimpleToastNotice(message: string): void {
    this.getUIContext().getPromptAction().showToast({ message: message, duration: 2600 });
    this.refreshSavedPairing();
  }

  /**
   * 统一三页签切换入口：状态变量驱动内容与图标着色，同时经 TabsController.changeIndex
   * 显式驱动 API 26 悬浮胶囊底栏的选中滑块，避免 index 单向绑定在 barFloatingStyle 下
   * 出现「文字已选中但滑块停在旧页签 / 无滑块」的设备差异。
   */
  private selectTab(index: number, syncController: boolean = true): void {
    const target: number = index < 0 ? 0 : (index > 2 ? 2 : index);
    if (this.currentTab !== target) {
      this.currentTab = target;
    }
    if (syncController) {
      try {
        this.tabsController.changeIndex(target);
      } catch (_) {
      }
    }
    this.refreshSavedPairing();
  }

  private handleQuickAction(action: string): void {
    if (action === 'Home') {
      if (this.navStack.getAllPathName().length > 0) {
        this.navStack.clear();
      }
      this.selectTab(0);
      return;
    }
    if (action === 'CameraSend') {
      this.handleCameraQuickSend();
      return;
    }
    if (action === 'SendFile' || action === 'ReceiveShare' || action === 'RemoteControl' || action === 'SendConfirm') {
      this.selectTab(1);
      this.openRoute(action);
    }
  }

  private async handleCameraQuickSend(): Promise<void> {
    const ctx = this.hostContext();
    if (ctx === undefined) {
      return;
    }
    const capture = await capturePhotoForUpload(ctx);
    if (!capture.captured) {
      if (capture.message !== '已取消拍照。') {
        this.getUIContext().getPromptAction().showToast({ message: capture.message, duration: 2400 });
      }
      return;
    }
    await this.handleIncomingShare({
      payloadType: 'file',
      title: '拍照直传照片',
      textContent: '',
      fileUri: capture.uri,
      fileUris: [capture.uri]
    });
  }

  private goManageDevicesTab(): void {
    if (this.navStack.getAllPathName().length > 0) {
      this.navStack.clear();
    }
    this.selectTab(0);
    this.refreshSavedPairing();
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
      this.refreshPairingPending = true;
      return;
    }
    this.loadingPairing = true;
    try {
      const ctx = this.hostContext();
      this.targetComputer = await resolvePrimaryTargetComputer(ctx);
      this.savedPairing = await loadPairingSummary();
      if (ctx !== undefined) {
        syncWidgetCards(
          ctx,
          this.hasActiveTargetPairing(),
          this.pairedComputerName(),
          this.targetComputer.isOnline,
          peekBackgroundKeepAliveEnabled(),
          this.targetComputer.needsRepairing
        ).catch(() => {
        });
      }
    } catch (_) {
      this.savedPairing = undefined;
    } finally {
      this.loadingPairing = false;
      if (this.refreshPairingPending) {
        this.refreshPairingPending = false;
        this.refreshSavedPairing();
      }
    }
  }

  private async refreshMessageState(): Promise<void> {
    const context = this.hostContext();
    if (context === undefined) {
      return;
    }
    try {
      const pending = await loadPendingMessages(context);
      this.pendingMessageCount = pending.length;
      this.inboundMessages = await loadInboundComputerMessages(context);
      this.sentMessages = await loadSentComputerMessages(context);
    } catch (_) {
    }
    this.refreshClockSyncText();
  }

  private refreshClockSyncText(): void {
    const devId = this.pairedDeviceId();
    if (devId.length === 0) {
      this.clockSyncText = '';
      return;
    }
    const snap = getComputerClockSync(devId);
    if (snap === undefined || snap === null || snap.sampleCount <= 0) {
      this.clockSyncText = '';
      return;
    }
    this.clockSyncText = '时钟同步：偏移 ' + (snap.offsetUs / 1000).toFixed(2) +
      ' ms · 最小 RTT ' + (snap.minRttUs / 1000).toFixed(2) +
      ' ms（' + String(snap.sampleCount) + ' 样本）';
  }

  private async retryPendingQueue(): Promise<void> {
    const context = this.hostContext();
    const devId = this.pairedDeviceId();
    if (context === undefined || devId.length === 0) {
      return;
    }
    try {
      await flushPendingMessages(context, devId);
    } catch (_) {
    }
    this.refreshMessageState();
  }

  private async clearPendingQueue(): Promise<void> {
    const context = this.hostContext();
    if (context === undefined) {
      return;
    }
    const res = await this.getUIContext().getPromptAction().showDialog({
      title: '确认清空待发队列',
      message: '清空后所有待发送消息将被删除，且无法恢复。',
      buttons: [
        { text: '取消', color: '#666666' },
        { text: '确认清空', color: '#D93026' }
      ]
    });
    if (res.index !== 1) {
      return;
    }
    try {
      await clearPendingMessages(context);
    } catch (_) {
    }
    this.refreshMessageState();
  }

  private async clearAllMessageHistory(): Promise<void> {
    const context = this.hostContext();
    if (context === undefined) {
      return;
    }
    const res = await this.getUIContext().getPromptAction().showDialog({
      title: '确认清空收发消息记录',
      message: '清空后所有已接收与已发送的文本及链接记录将被删除，且无法恢复。',
      buttons: [
        { text: '取消', color: '#666666' },
        { text: '确认清空', color: '#D93026' }
      ]
    });
    if (res.index !== 1) {
      return;
    }
    try {
      await clearInboundComputerMessages(context);
      await clearSentComputerMessages(context);
    } catch (_) {
    }
    this.refreshMessageState();
  }

  private async copyTextToSystemPasteboard(content: string): Promise<void> {
    if (content.length === 0) {
      return;
    }
    try {
      const pasteData = pasteboard.createData(pasteboard.MIMETYPE_TEXT_PLAIN, content);
      const prop: pasteboard.PasteDataProperty = pasteData.getProperty();
      prop.shareOption = pasteboard.ShareOption.LOCALDEVICE;
      pasteData.setProperty(prop);
      await pasteboard.getSystemPasteboard().setData(pasteData);
      markAppPasteboardWrite(this.hostContext(), content);
      this.getUIContext().getPromptAction().showToast({ message: '已复制到手机剪贴板', duration: 2000 });
    } catch (_) {
      this.getUIContext().getPromptAction().showToast({ message: '复制失败，请重试', duration: 2000 });
    }
  }

  private hasActiveTargetPairing(): boolean {
    return this.targetComputer.hasPairing || this.savedPairing !== undefined;
  }

  private pairedEndpoint(): string {
    if (this.targetComputer.endpoint.length > 0) {
      return this.targetComputer.endpoint;
    }
    return this.savedPairing !== undefined ? `${this.savedPairing.address}:${this.savedPairing.port}` : '';
  }

  private pairedDeviceId(): string {
    if (this.targetComputer.deviceId.length > 0) {
      return this.targetComputer.deviceId;
    }
    return this.savedPairing !== undefined ? this.savedPairing.deviceId : '';
  }

  private pairedComputerName(): string {
    if (this.targetComputer.deviceName.length > 0) {
      return this.targetComputer.deviceName;
    }
    return this.hasActiveTargetPairing() ? 'Windows 电脑' : '';
  }

  private requestScreenShare(): void {
    const context = this.hostContext();
    if (context === undefined) {
      this.shareReason = '应用上下文未就绪，请稍后重试。';
      return;
    }
    ScreenShareSessionManager.shared().startSession(context as common.UIAbilityContext).catch(() => {
    });
  }

  private stopScreenShare(): void {
    ScreenShareSessionManager.shared().stopSession().catch(() => {
    });
  }

  private openRoute(route: string): void {
    if (route === 'Settings') {
      if (this.navStack.getAllPathName().length > 0) {
        this.navStack.clear();
      }
      this.selectTab(2);
      return;
    }
    const target: string = route === 'ScanConfirm' ? 'QrPair' : route;
    const names = this.navStack.getAllPathName();
    const top = names.length > 0 ? names[names.length - 1] : '';
    if (top === target) {
      return;
    }
    if (names.indexOf(target) >= 0) {
      this.navStack.popToName(target);
      return;
    }
    this.navStack.pushPathByName(target, '');
  }

  private async handlePasteSuccess(): Promise<void> {
    try {
      const sysBoard = pasteboard.getSystemPasteboard();
      const data = await sysBoard.getData();
      const text = data.getPrimaryText() ?? '';
      if (text.trim().length > 0) {
        const kind = classifyTextOrLink(text);
        this.draft = {
          kind: kind,
          title: kind === 'link' ? '剪贴板链接' : '剪贴板文本',
          content: text,
          sizeText: `${text.length} 字符`,
          sourceLabel: '系统剪贴板',
          sendStatus: 'ready',
          statusMessage: '已读取剪贴板草稿，核对无误后点击「发送到电脑」。'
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

  private async handleSendDraft(): Promise<void> {
    if (this.draft.content.trim().length === 0) {
      this.draft.sendStatus = 'empty';
      this.draft.statusMessage = '草稿为空，请先粘贴或手工输入内容。';
      return;
    }
    const targetDevId = this.pairedDeviceId();
    if (!this.hasActiveTargetPairing() || targetDevId.length === 0) {
      this.draft.sendStatus = 'failed';
      this.draft.statusMessage = '尚未配对电脑，请先完成电脑配对。';
      return;
    }
    if (this.draft.sendStatus === 'sending') {
      return;
    }
    const context = this.hostContext();
    if (context === undefined) {
      this.draft.sendStatus = 'failed';
      this.draft.statusMessage = '应用上下文未就绪，请稍后重试。';
      return;
    }
    this.draft.sendStatus = 'sending';
    this.draft.statusMessage = '正在发送文本到电脑…';
    try {
      let pairing = await loadStoredPairingByDevice(targetDevId);
      if (pairing === undefined) {
        pairing = await loadStoredPairing();
      }
      if (pairing === undefined) {
        this.draft.sendStatus = 'failed';
        this.draft.statusMessage = '配对信息已失效，请前往设备页重新配对后再发送。';
        return;
      }
      const outcome = await sendOrQueueMessage(context, pairing, this.draft.content, this.draft.title);
      this.draft.sendStatus = outcome.status;
      this.draft.statusMessage = outcome.statusMessage;
      this.pendingMessageCount = outcome.queuedCount;
      if (outcome.status === 'sent') {
        this.draft.content = '';
        this.refreshMessageState();
        this.getUIContext().getPromptAction().showToast({
          message: `已发送至 ${this.pairedComputerName()}`,
          duration: 2000
        });
      } else if (outcome.status === 'queued') {
        this.draft.content = '';
        this.refreshMessageState();
      }
    } catch (_) {
      this.draft.sendStatus = 'failed';
      this.draft.statusMessage = '发送文本失败，请稍后重试。';
    }
  }

  /** 统一取出分享载荷中的全部文件 URI，兼容仅有 fileUri 的旧载荷。 */
  private shareFileUrisOf(payload: IncomingSharePayload): string[] {
    const uris: string[] = [];
    for (let index = 0; index < payload.fileUris.length; index++) {
      const uri: string = payload.fileUris[index];
      if (uri.length > 0 && uris.indexOf(uri) < 0) {
        uris.push(uri);
      }
    }
    if (uris.length === 0 && payload.fileUri.length > 0) {
      uris.push(payload.fileUri);
    }
    return uris;
  }

  /** 确保目标路由位于栈顶；已在栈内时先 pop 到目标再重建，以便上传面板重新同步模块级待发队列且不产生重复实例。 */
  private ensureRouteOnTop(route: string): void {
    const names = this.navStack.getAllPathName();
    const top = names.length > 0 ? names[names.length - 1] : '';
    if (top === route) {
      this.navStack.replacePathByName(route, '', false);
    } else if (names.indexOf(route) >= 0) {
      this.navStack.popToName(route);
      this.navStack.replacePathByName(route, '', false);
    } else {
      this.navStack.pushPathByName(route, '');
    }
  }

  private showShareToast(message: string, duration: number = 2800): void {
    this.getUIContext().getPromptAction().showToast({ message: message, duration: duration });
  }

  /** 系统分享文本/链接：默认电脑在线时免二次确认直投，离线或失败时载入草稿留待用户重发。 */
  private async handleIncomingTextShare(payload: IncomingSharePayload): Promise<void> {
    const shareKind: string = payload.payloadType;
    const shareTitle: string = payload.title.length > 0 ? payload.title :
      (payload.payloadType === 'link' ? '系统分享链接' : '系统分享文本');
    this.draft = {
      kind: payload.payloadType,
      title: shareTitle,
      content: payload.textContent,
      sizeText: String(utf8ByteLength(payload.textContent)) + ' 字节',
      sourceLabel: '系统分享',
      sendStatus: 'ready',
      statusMessage: '已接收系统分享内容。'
    };
    const context = this.hostContext();
    const target = context !== undefined ? await resolvePrimaryTargetComputer(context) : this.targetComputer;
    this.targetComputer = target;
    const targetDevId = target.deviceId;
    if (context === undefined || !target.hasPairing || targetDevId.length === 0) {
      this.draft.statusMessage = '尚未配对电脑，请先完成配对后再发送分享内容。';
      this.ensureRouteOnTop('SendConfirm');
      this.showShareToast('请先与电脑完成配对后再发送分享内容');
      return;
    }
    const targetName = target.deviceName.length > 0 ? target.deviceName : this.pairedComputerName();
    if (!target.isOnline) {
      this.draft.statusMessage = `电脑 ${targetName} 当前离线，内容已载入草稿，稍后可点击「发送到电脑」重发。`;
      this.ensureRouteOnTop('SendConfirm');
      this.showShareToast(`电脑 ${targetName} 当前离线，内容已载入草稿`);
      return;
    }
    try {
      let pairing = await loadStoredPairingByDevice(targetDevId);
      if (pairing === undefined) {
        pairing = await loadStoredPairing();
      }
      if (pairing === undefined) {
        this.draft.statusMessage = '配对信息已失效，请前往设备页重新配对后再发送。';
        this.ensureRouteOnTop('SendConfirm');
        return;
      }
      const outcome = await sendOrQueueMessage(context, pairing, payload.textContent, shareTitle);
      this.pendingMessageCount = outcome.queuedCount;
      this.draft.sendStatus = outcome.status;
      this.draft.statusMessage = outcome.statusMessage;
      if (outcome.status === 'sent') {
        this.draft.content = '';
        this.refreshMessageState();
        this.showShareToast(`已直投到 ${targetName}`, 2000);
      } else if (outcome.status === 'queued') {
        this.draft.content = '';
        this.draft.sendStatus = 'queued';
        this.draft.statusMessage = `电脑暂时不可达，内容已排队，恢复在线后自动重发（${shareKind === 'link' ? '链接' : '文本'}）。`;
        this.refreshMessageState();
        this.showShareToast('电脑暂时不可达，分享内容已排队稍后自动重发');
      } else {
        this.draft.statusMessage = outcome.statusMessage;
        this.ensureRouteOnTop('SendConfirm');
        this.showShareToast('未能直投到电脑，内容已载入草稿，可稍后重试');
      }
    } catch (_) {
      this.draft.sendStatus = 'failed';
      this.draft.statusMessage = '发送分享内容失败，已载入草稿，可稍后重试。';
      this.ensureRouteOnTop('SendConfirm');
      this.showShareToast('发送分享内容失败，内容已载入草稿');
    }
  }

  /** 系统分享文件/多图：已配对默认电脑时直接自动直投（首个立即启动，其余入队），无需二次确认。 */
  private async handleIncomingFileShare(payload: IncomingSharePayload): Promise<void> {
    const uris = this.shareFileUrisOf(payload);
    if (uris.length === 0) {
      return;
    }
    if (this.handlingShareFile) {
      this.showShareToast('正在处理上一份系统分享文件，请稍候…', 2000);
      return;
    }
    this.handlingShareFile = true;
    try {
      const context = this.hostContext();
      if (context === undefined) {
        this.showShareToast('应用上下文未就绪，请稍后重试');
        return;
      }
      const target = await resolvePrimaryTargetComputer(context);
      this.targetComputer = target;
      if (!target.hasPairing || target.deviceId.length === 0) {
        this.ensureRouteOnTop('SendFile');
        this.showShareToast('请先与电脑完成配对后再发送分享文件');
        return;
      }
      const targetName = target.deviceName.length > 0 ? target.deviceName : this.pairedComputerName();
      const result = await enqueueIncomingUploadUris(context, target.deviceId, uris);
      this.ensureRouteOnTop('SendFile');
      if (!result.started && !result.appendedToActive) {
        this.showShareToast(result.message);
        return;
      }
      if (result.appendedToActive) {
        this.showShareToast(result.message);
      } else {
        this.showShareToast(`正在直投 ${uris.length} 个文件到 ${targetName}`);
      }
    } catch (_) {
      this.showShareToast('无法读取分享的文件，请重试');
    } finally {
      this.handlingShareFile = false;
    }
  }

  private async handleIncomingShare(payload: IncomingSharePayload): Promise<void> {
    if (payload.payloadType === 'file') {
      await this.handleIncomingFileShare(payload);
      return;
    }
    await this.handleIncomingTextShare(payload);
  }

  private routeTitle(name: string): string {
    if (name === 'SendFile') {
      return '发送文件到电脑';
    }
    if (name === 'ReceiveShare') {
      return '接收电脑分享';
    }
    if (name === 'QrPair' || name === 'PairAndUpload') {
      return '扫码配对电脑';
    }
    if (name === 'DeviceDetail') {
      return '设备详情';
    }
    if (name === 'SendConfirm') {
      return '文本与剪贴板';
    }
    if (name === 'ScreenShare') {
      return '共享手机屏幕';
    }
    if (name === 'RemoteControl') {
      return '无线触控与 PPT 遥控';
    }
    return '开发者与实验诊断';
  }

  @Builder
  FloatingTabItem(title: string, iconName: string, idx: number, testId: string) {
    Row({ space: 6 }) {
      HarmonyIcon({
        name: iconName,
        iconSize: 19,
        iconColor: this.currentTab === idx ? $r('app.color.brand_primary') : $r('app.color.text_secondary'),
        strokeWidthValue: this.currentTab === idx ? 2.1 : 1.7
      })
      Text(title)
        .fontSize(14)
        .fontWeight(this.currentTab === idx ? FontWeight.Bold : FontWeight.Medium)
        .fontColor(this.currentTab === idx ? $r('app.color.brand_primary') : $r('app.color.text_secondary'))
    }
    .id(testId)
    .layoutWeight(1)
    .height(44)
    .justifyContent(FlexAlign.Center)
    .alignItems(VerticalAlign.Center)
    .borderRadius(22)
    .backgroundColor(this.currentTab === idx ? $r('app.color.brand_soft_bg') : '#00000000')
    .onClick(() => {
      if (this.currentTab !== idx) {
        this.selectTab(idx);
      }
    })
  }

  @Builder
  CustomNativeTabBar(
    title: string,
    symbolRes: Resource,
    iconSize: number,
    idx: number,
    testId: string
  ) {
    Row({ space: 6 }) {
      SymbolGlyph(symbolRes)
        .fontSize(iconSize)
        .fontColor([this.currentTab === idx ? $r('app.color.brand_primary') : $r('app.color.text_secondary')])
        .fontWeight(this.currentTab === idx ? FontWeight.Medium : FontWeight.Regular)
        .renderingStrategy(SymbolRenderingStrategy.SINGLE)
      Text(title)
        .fontSize(14)
        .fontWeight(this.currentTab === idx ? FontWeight.Bold : FontWeight.Medium)
        .fontColor(this.currentTab === idx ? $r('app.color.brand_primary') : $r('app.color.text_secondary'))
        .maxLines(1)
    }
    .id(testId)
    .width('100%')
    .height('100%')
    .justifyContent(FlexAlign.Center)
    .alignItems(VerticalAlign.Center)
    .backgroundColor(Color.Transparent)
    .stateStyles({
      normal: {
        .backgroundColor(Color.Transparent)
      },
      pressed: {
        .backgroundColor(Color.Transparent)
      },
      focused: {
        .backgroundColor(Color.Transparent)
      }
    })
  }

  @Builder
  PageRouter(name: string) {
    NavDestination() {
      if (name === 'Diagnostics') {
        DiagnosticsView({ pairingOnly: !this.isDebug })
      } else {
        Scroll() {
          if (name === 'ReceiveShare') {
            ReceiveShareView({
              hasPairing: this.hasActiveTargetPairing(),
              targetComputerName: this.pairedComputerName(),
              isTargetOnline: this.targetComputer.isOnline,
              needsRepairing: this.targetComputer.needsRepairing,
              pairedDeviceId: this.pairedDeviceId(),
              onGoManageDevices: () => { this.goManageDevicesTab(); },
              onGoQrPair: () => { this.openRoute('QrPair'); }
            })
          } else if (name === 'SendFile') {
            SendFileView({
              hasPairing: this.hasActiveTargetPairing(),
              targetComputerName: this.pairedComputerName(),
              isTargetOnline: this.targetComputer.isOnline,
              needsRepairing: this.targetComputer.needsRepairing,
              pairedDeviceId: this.pairedDeviceId(),
              onGoManageDevices: () => { this.goManageDevicesTab(); },
              onGoQrPair: () => { this.openRoute('QrPair'); }
            })
          } else if (name === 'QrPair' || name === 'PairAndUpload') {
            QrPairView({
              hasPairing: this.hasActiveTargetPairing(),
              currentComputerName: this.pairedComputerName(),
              onPairedSuccess: () => {
                this.refreshSavedPairing();
                this.navStack.pop();
              }
            })
          } else if (name === 'DeviceDetail') {
            DeviceDetailView({
              hasPairing: this.hasActiveTargetPairing(),
              targetComputerName: this.pairedComputerName(),
              pairedEndpoint: this.pairedEndpoint(),
              pairedDeviceId: this.pairedDeviceId(),
              onOpenRoute: (r: string) => { this.openRoute(r); }
            })
          } else if (name === 'SendConfirm') {
            SendConfirmView({
              draft: this.draft,
              hasPairing: this.hasActiveTargetPairing(),
              targetComputerName: this.pairedComputerName(),
              isTargetOnline: this.targetComputer.isOnline,
              needsRepairing: this.targetComputer.needsRepairing,
              pairedDeviceId: this.pairedDeviceId(),
              pendingQueueCount: this.pendingMessageCount,
              inboundMessages: this.inboundMessages,
              sentMessages: this.sentMessages,
              clockSyncSummary: this.clockSyncText,
              onGoManageDevices: () => { this.goManageDevicesTab(); },
              onGoQrPair: () => { this.openRoute('QrPair'); },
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
              },
              onRetryQueue: () => { this.retryPendingQueue(); },
              onClearQueue: () => { this.clearPendingQueue(); },
              onCopyInbound: (content: string) => { this.copyTextToSystemPasteboard(content); },
              onClearAllHistory: () => { this.clearAllMessageHistory(); }
            })
          } else if (name === 'ScreenShare') {
            ScreenShareView({
              hasPairing: this.hasActiveTargetPairing(),
              targetComputerName: this.pairedComputerName(),
              isTargetOnline: this.targetComputer.isOnline,
              needsRepairing: this.targetComputer.needsRepairing,
              shareStatus: this.shareStatus,
              shareReason: this.shareReason,
              onGoManageDevices: () => { this.goManageDevicesTab(); },
              onGoQrPair: () => { this.openRoute('QrPair'); },
              onRequestShare: () => {
                this.requestScreenShare();
              },
              onStopShare: () => {
                this.stopScreenShare();
              }
            })
          } else if (name === 'RemoteControl') {
            RemoteControlView({
              hasPairing: this.hasActiveTargetPairing(),
              targetComputerName: this.pairedComputerName(),
              isTargetOnline: this.targetComputer.isOnline,
              needsRepairing: this.targetComputer.needsRepairing,
              pairedDeviceId: this.pairedDeviceId(),
              onGoManageDevices: () => { this.goManageDevicesTab(); },
              onGoQrPair: () => { this.openRoute('QrPair'); },
              onScrollLockChange: (locked: boolean) => { this.remoteScrollLocked = locked; }
            })
          }
        }
        .width('100%')
        .height('100%')
        .padding({ bottom: 24 + this.bottomSafeInsetVp })
        .align(Alignment.Top)
        .enableScrollInteraction(name !== 'RemoteControl' || !this.remoteScrollLocked)
      }
    }
    .title(this.routeTitle(name))
    .padding({ top: this.topSafeInsetVp })
    .linearGradient({
      angle: 162,
      colors: [
        [$r('app.color.page_bg'), 0.0],
        [$r('app.color.page_glow_mid_top'), 0.30],
        [$r('app.color.page_glow_mid_bottom'), 0.66],
        [$r('app.color.page_glow_bottom'), 1.0]
      ]
    })
    .onShown(() => { this.refreshSavedPairing(); this.refreshMessageState(); })
    .onHidden(() => { this.remoteScrollLocked = false; })
    .onWillDisappear(() => { this.remoteScrollLocked = false; })
  }

  build() {
    Stack({ alignContent: Alignment.Top }) {
      Navigation(this.navStack) {
        Stack({ alignContent: Alignment.Bottom }) {
          // 全屏连续对角微光背景：窗口已开启 setWindowLayoutFullScreen(true)，零安全区拼缝断层
          Column()
            .width('100%')
            .height('100%')
            .linearGradient({
              angle: 162,
              colors: [
                [$r('app.color.page_bg'), 0.0],
                [$r('app.color.page_glow_mid_top'), 0.30],
                [$r('app.color.page_glow_mid_bottom'), 0.66],
                [$r('app.color.page_glow_bottom'), 1.0]
              ]
            })

          // 内容层 + 顶部悬浮毛玻璃标题栏（滚动内容从状态栏和标题栏下方模糊穿过）
          Stack({ alignContent: Alignment.Top }) {
            // 恢复更好看的原版 Tabs.barFloatingStyle（去掉冲突的单向 index 与 barMode，缓存样式与材质单例）
            Tabs({ barPosition: BarPosition.End, controller: this.tabsController }) {
              TabContent() {
                Scroll() {
                  Column() {
                    DevicesTabView({
                      hasPairing: this.hasActiveTargetPairing(),
                      pairedEndpoint: this.pairedEndpoint(),
                      pairedDeviceId: this.pairedDeviceId(),
                      onOpenRoute: (r: string) => { this.openRoute(r); },
                      onRefreshPairing: () => { this.refreshSavedPairing(); }
                    })
                  }
                  .padding({ top: this.topSafeInsetVp + 70, bottom: this.bottomSafeInsetVp + 116 })
                }
                .width('100%')
                .height('100%')
                .scrollBar(BarState.Off)
                .align(Alignment.Top)
              }
              .tabBar(this.CustomNativeTabBar('设备', $r('sys.symbol.pc_and_phone_fill'), 21, 0, 'tab-devices'))

              TabContent() {
                Scroll() {
                  Column() {
                    TransfersTabView({
                      hasPairing: this.hasActiveTargetPairing(),
                      targetComputerName: this.pairedComputerName(),
                      isTargetOnline: this.targetComputer.isOnline,
                      needsRepairing: this.targetComputer.needsRepairing,
                      shareStatus: this.shareStatus,
                      pendingMessageCount: this.pendingMessageCount,
                      onOpenRoute: (r: string) => { this.openRoute(r); },
                      onGoDevicesTab: () => { this.selectTab(0); },
                      onCameraQuickSend: () => { this.handleCameraQuickSend(); }
                    })
                  }
                  .padding({ top: this.topSafeInsetVp + 70, bottom: this.bottomSafeInsetVp + 116 })
                }
                .width('100%')
                .height('100%')
                .scrollBar(BarState.Off)
                .align(Alignment.Top)
              }
              .tabBar(this.CustomNativeTabBar('传输', $r('sys.symbol.arrow_left_arrow_right'), 20, 1, 'tab-transfers'))

              TabContent() {
                Scroll() {
                  Column() {
                    SettingsPrivacyView({
                      hasPairing: this.hasActiveTargetPairing(),
                      targetComputerName: this.pairedComputerName(),
                      pairedEndpoint: this.pairedEndpoint(),
                      pairedDeviceId: this.pairedDeviceId(),
                      onOpenQrPair: () => { this.openRoute('QrPair'); },
                      onOpenDiagnostics: () => { this.openRoute('Diagnostics'); }
                    })
                  }
                  .padding({ top: this.topSafeInsetVp + 70, bottom: this.bottomSafeInsetVp + 116 })
                }
                .width('100%')
                .height('100%')
                .scrollBar(BarState.Off)
                .align(Alignment.Top)
              }
              .tabBar(this.CustomNativeTabBar('设置', $r('sys.symbol.gearshape'), 20, 2, 'tab-settings'))
            }
            .width('100%')
            .height('100%')
            .vertical(false)
            .barPosition(BarPosition.End)
            .scrollable(true)
            .attributeModifier(this.floatingTabsModifier)
            .onChange((idx: number) => {
              this.selectTab(idx, false);
            })

            // 顶部悬浮毛玻璃标题栏（覆盖状态栏区域，与全屏连续渐变自然融合）
            Row({ space: 10 }) {
              Image($r('app.media.app_icon'))
                .width(30)
                .height(30)
                .borderRadius(8)
                .objectFit(ImageFit.Contain)
                .draggable(false)
              Text('鸿窗互联')
                .fontSize(25)
                .fontWeight(FontWeight.Bold)
                .fontColor($r('app.color.text_primary'))
              Blank()
            }
            .width('100%')
            .height(56 + this.topSafeInsetVp)
            .padding({ left: 20, right: 20, top: this.topSafeInsetVp })
            .alignItems(VerticalAlign.Center)
            .backgroundColor($r('app.color.header_glass_bg'))
            .backdropBlur(20)
          }
          .width('100%')
          .height('100%')

          // 非 API 26 / 不支持沉浸光感材质时降级为自定义毛玻璃悬浮胶囊底栏
          if (!this.liquidGlassActive) {
            Row({ space: 12 }) {
              this.FloatingTabItem('设备', 'devices', 0, 'tab-devices')
              this.FloatingTabItem('传输', 'transfer', 1, 'tab-transfers')
              this.FloatingTabItem('设置', 'settings', 2, 'tab-settings')
            }
            .width('90%')
            .height(56)
            .padding(6)
            .margin({ bottom: 18 + this.bottomSafeInsetVp })
            .borderRadius(28)
            .backgroundColor($r('app.color.floating_bar_bg'))
            .backgroundBlurStyle(BlurStyle.COMPONENT_ULTRA_THIN)
            .border({ width: 0.8, color: $r('app.color.floating_bar_border') })
            .shadow({ radius: 22, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 8 })
          }
        }
        .width('100%')
        .height('100%')
      }
      .mode(NavigationMode.Stack)
      .hideTitleBar(true)
      .backgroundColor(Color.Transparent)
      .onNavBarStateChange((isVisible: boolean) => { if (isVisible) { this.refreshSavedPairing(); } })
      .navDestination(this.PageRouter)

      // 底部 5 秒模态弹窗 A：收到电脑文件分享 / 新消息 / 凭证失效时提供一键跳转，5 秒无操作自动取消
      if (this.actionModal.visible && !this.clipboardPrompt.visible) {
        Stack({ alignContent: Alignment.Bottom }) {
          Column()
            .width('100%')
            .height('100%')
            .backgroundColor('#4D000000')
            .onClick(() => {
              this.cancelActionModal();
            })

          Column() {
            Column({ space: 14 }) {
              Text(this.actionModal.title)
                .id('action-modal-title')
                .fontSize(15)
                .fontWeight(FontWeight.Bold)
                .fontColor($r('app.color.text_primary'))
                .lineHeight(22)
                .width('100%')

              if (this.actionModal.detail.length > 0) {
                Text(this.actionModal.detail)
                  .id('action-modal-detail')
                  .fontSize(13)
                  .fontColor($r('app.color.text_secondary'))
                  .lineHeight(19)
                  .maxLines(3)
                  .textOverflow({ overflow: TextOverflow.Ellipsis })
                  .width('100%')
              }

              Row({ space: 12 }) {
                Button('取消 (' + String(this.actionModalCountdownSec) + 's)', { type: ButtonType.Capsule })
                  .id('action-modal-dismiss')
                  .layoutWeight(1)
                  .height(42)
                  .fontSize(15)
                  .attributeModifier(pillGlass('secondary'))
                  .fontColor($r('app.color.btn_secondary_text'))
                  .onClick(() => {
                    this.cancelActionModal();
                  })

                Button(this.actionModal.confirmLabel, { type: ButtonType.Capsule })
                  .id('action-modal-confirm')
                  .layoutWeight(1)
                  .height(42)
                  .fontSize(15)
                  .attributeModifier(pillGlass('primary'))
                  .fontColor('#FFFFFF')
                  .onClick(() => {
                    this.confirmActionModalJump();
                  })
              }
              .width('100%')
            }
            .width('100%')
            .padding(22)
            .borderRadius(28)
            .backgroundColor($r('app.color.modal_card_bg'))
            .backgroundBlurStyle(BlurStyle.COMPONENT_THICK)
            .border({ width: 0.8, color: $r('app.color.floating_bar_border') })
            .shadow({ radius: 28, color: '#33000000', offsetX: 0, offsetY: 10 })
          }
          .width('100%')
          .padding({ left: 16, right: 16, bottom: 24 + this.bottomSafeInsetVp })
        }
        .width('100%')
        .height('100%')
        .zIndex(95)
      }

      // 底部 5 秒模态弹窗 B：前台剪贴板快捷发送确认弹窗（带 PasteButton 安全控件）
      if (this.clipboardPrompt.visible) {
        Stack({ alignContent: Alignment.Bottom }) {
          Column()
            .width('100%')
            .height('100%')
            .backgroundColor('#4D000000')
            .onClick(() => {
              this.cancelClipboardModal();
            })

          Column() {
            Column({ space: 18 }) {
              Text('检测到新复制文本，是否发送到您的' +
                (this.clipboardPrompt.isDefaultTarget === true ? '默认电脑 ' : '已配对电脑 ') +
                this.clipboardPrompt.targetDeviceName)
                .id('foreground-clipboard-modal-title')
                .fontSize(15)
                .fontWeight(FontWeight.Medium)
                .fontColor($r('app.color.text_primary'))
                .lineHeight(22)
                .width('100%')

              Row({ space: 12 }) {
                Button('取消 (' + String(this.clipboardCountdownSec) + 's)', { type: ButtonType.Capsule })
                  .id('foreground-clipboard-dismiss')
                  .layoutWeight(1)
                  .height(42)
                  .fontSize(15)
                  .attributeModifier(pillGlass('secondary'))
                  .fontColor($r('app.color.btn_secondary_text'))
                  .onClick(() => {
                    this.cancelClipboardModal();
                  })

                Column() {
                  PasteButton({ icon: PasteIconStyle.LINES, text: PasteDescription.PASTE, buttonType: ButtonType.Capsule })
                    .id('foreground-clipboard-quick-send')
                    .width('100%')
                    .height(40)
                    .fontSize(15)
                    .backgroundColor($r('app.color.brand_primary'))
                    .fontColor('#FFFFFF')
                    .onClick((_event: ClickEvent, result: PasteButtonOnClickResult) => {
                      if (result === PasteButtonOnClickResult.SUCCESS) {
                        const targetId = this.clipboardPrompt.targetDeviceId;
                        const targetName = this.clipboardPrompt.targetDeviceName;
                        const count = this.clipboardPrompt.changeCount;
                        this.clearClipboardCountdownTimer();
                        const ctx = this.hostContext();
                        if (ctx !== undefined) {
                          confirmForegroundClipboardQuickSend(ctx, targetId, targetName, count).catch(() => {});
                        }
                      } else {
                        this.getUIContext().getPromptAction().showToast({ message: '未获剪贴板临时授权', duration: 2000 });
                      }
                    })
                }
                .layoutWeight(1)
              }
              .width('100%')
            }
            .width('100%')
            .padding(22)
            .borderRadius(28)
            .backgroundColor($r('app.color.modal_card_bg'))
            .backgroundBlurStyle(BlurStyle.COMPONENT_THICK)
            .border({ width: 0.8, color: $r('app.color.floating_bar_border') })
            .shadow({ radius: 28, color: '#33000000', offsetX: 0, offsetY: 10 })
          }
          .width('100%')
          .padding({ left: 16, right: 16, bottom: 24 + this.bottomSafeInsetVp })
        }
        .width('100%')
        .height('100%')
        .zIndex(100)
      }
    }
    .width('100%')
    .height('100%')
  }
}
