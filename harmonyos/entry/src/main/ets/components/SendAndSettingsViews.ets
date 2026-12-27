/**
 * @file 统一模板的文本/剪贴板协同视图与支持白天/黑夜主题切换的设置隐私页。
 */
import { common } from '@kit.AbilityKit';
import { AutoConnectOption, createAutoConnectOptions, SendDraft } from '../model/FrontendModels';
import { InboundComputerMessage, SentComputerMessage } from '../messages/MessageClient';
import { TargetComputerHeaderCard } from './TabsAndDetailViews';
import { pillGlass } from './ImmersiveGlass';
import {
  AppThemeMode,
  AutoConnectMode,
  loadBackgroundKeepAliveSetting,
  loadDiscoveryPreferences,
  loadForegroundAutoCopySetting,
  loadForegroundAutoSendClipboardSetting,
  loadHapticsSetting,
  loadThemePreference,
  saveBackgroundKeepAliveSetting,
  saveDiscoveryPreferences,
  saveForegroundAutoCopySetting,
  saveForegroundAutoSendClipboardSetting,
  saveHapticsSetting,
  saveThemePreference
} from '../services/DiscoveryUiBridge';

interface CombinedMessageRow {
  key: string;
  isInbound: boolean;
  kind: string;
  deviceName: string;
  content: string;
  createdAtMs: number;
}

interface ThemeSegmentOption {
  mode: AppThemeMode;
  label: string;
}

function formatMessageTime(ms: number): string {
  const date = new Date(ms);
  const pad = (n: number): string => (n < 10 ? '0' + String(n) : String(n));
  return `${pad(date.getMonth() + 1)}-${pad(date.getDate())} ${pad(date.getHours())}:${pad(date.getMinutes())}`;
}

/**
 * 子页面 3：文本与剪贴板协同专页（统一三段式模板：目标电脑头部 -> 粘贴/输入草稿 -> 双向文本收发记录）。
 */
@Component
export struct SendConfirmView {
  @Link draft: SendDraft;
  @Prop hasPairing: boolean = false;
  @Prop targetComputerName: string = '';
  @Prop isTargetOnline: boolean = false;
  @Prop needsRepairing: boolean = false;
  @Prop pairedDeviceId: string = '';
  @Prop pendingQueueCount: number = 0;
  @Prop inboundMessages: InboundComputerMessage[] = [];
  @Prop sentMessages: SentComputerMessage[] = [];
  @Prop clockSyncSummary: string = '';
  onGoManageDevices: () => void = () => {};
  onGoQrPair: () => void = () => {};
  onPasteSuccess: () => void = () => {};
  onPasteDeny: () => void = () => {};
  onSendDraft: () => void = () => {};
  onClearDraft: () => void = () => {};
  onRetryQueue: () => void = () => {};
  onClearQueue: () => void = () => {};
  onCopyInbound: (content: string) => void = () => {};
  onClearAllHistory: () => void = () => {};

  private draftStatusColor(): ResourceColor {
    if (this.draft.sendStatus === 'failed') {
      return $r('app.color.status_danger_fg');
    }
    if (this.draft.sendStatus === 'sent') {
      return $r('app.color.status_success_fg');
    }
    if (this.draft.sendStatus === 'queued') {
      return $r('app.color.status_warning_fg');
    }
    return $r('app.color.brand_primary');
  }

  private buildCombinedMessages(): CombinedMessageRow[] {
    const merged: CombinedMessageRow[] = [];
    for (let i = 0; i < this.inboundMessages.length; i++) {
      const m = this.inboundMessages[i];
      merged.push({
        key: 'in-' + m.messageId,
        isInbound: true,
        kind: m.kind,
        deviceName: m.deviceName.length > 0 ? m.deviceName : '电脑',
        content: m.content,
        createdAtMs: m.createdAtMs
      });
    }
    for (let i = 0; i < this.sentMessages.length; i++) {
      const s = this.sentMessages[i];
      merged.push({
        key: 'out-' + s.messageId,
        isInbound: false,
        kind: s.kind,
        deviceName: s.deviceName.length > 0 ? s.deviceName : '电脑',
        content: s.content,
        createdAtMs: s.createdAtMs
      });
    }
    merged.sort((a: CombinedMessageRow, b: CombinedMessageRow): number => b.createdAtMs - a.createdAtMs);
    if (merged.length > 60) {
      return merged.slice(0, 60);
    }
    return merged;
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
          Text('发送文本或剪贴板')
            .fontSize(16)
            .fontWeight(FontWeight.Bold)
            .fontColor($r('app.color.text_primary'))
            .layoutWeight(1)
          PasteButton({ icon: PasteIconStyle.LINES, text: PasteDescription.PASTE, buttonType: ButtonType.Capsule })
            .id('send-confirm-paste')
            .height(32)
            .fontSize(13)
            .backgroundColor($r('app.color.brand_primary'))
            .fontColor('#FFFFFF')
            .padding({ left: 12, right: 12 })
            .onClick((_event: ClickEvent, result: PasteButtonOnClickResult) => {
              if (result === PasteButtonOnClickResult.SUCCESS) {
                this.onPasteSuccess();
              } else {
                this.onPasteDeny();
              }
            })
        }
        .width('100%')

        if (this.draft.sourceLabel.length > 0 || this.draft.sizeText.length > 0) {
          Text(`草稿来源：${this.draft.sourceLabel.length > 0 ? this.draft.sourceLabel : '手工输入'}` +
            (this.draft.sizeText.length > 0 ? ` · ${this.draft.sizeText}` : ''))
            .fontSize(12)
            .fontColor($r('app.color.text_secondary'))
            .width('100%')
        }

        TextArea({ text: this.draft.content, placeholder: '输入文本或链接，或点击右上角粘贴' })
          .id('send-confirm-input')
          .fontSize(14)
          .fontColor($r('app.color.text_primary'))
          .backgroundColor($r('app.color.card_subtle_bg'))
          .borderRadius(16)
          .height(104)
          .width('100%')
          .onChange((value: string) => {
            this.draft.content = value;
            this.draft.sendStatus = value.trim().length > 0 ? 'ready' : 'empty';
          })

        if (this.draft.statusMessage.length > 0) {
          Text(this.draft.statusMessage)
            .fontSize(12)
            .fontColor(this.draftStatusColor())
            .width('100%')
        }

        Row({ space: 10 }) {
          Button('清空草稿', { type: ButtonType.Capsule })
            .fontSize(13)
            .height(40)
            .layoutWeight(1)
            .attributeModifier(pillGlass('secondary'))
            .fontColor($r('app.color.btn_secondary_text'))
            .onClick(() => { this.onClearDraft(); })
          Button(this.draft.sendStatus === 'sending' ? '发送中…' : '发送到电脑', { type: ButtonType.Capsule })
            .id('send-confirm-submit')
            .fontSize(13)
            .height(40)
            .layoutWeight(1)
            .attributeModifier(pillGlass((this.hasPairing && this.draft.sendStatus !== 'sending') ? 'primary' : 'disabled'))
            .fontColor(this.hasPairing ? '#FFFFFF' : $r('app.color.btn_disabled_text'))
            .enabled(this.hasPairing && this.draft.sendStatus !== 'sending')
            .onClick(() => { this.onSendDraft(); })
        }
        .width('100%')

        if (this.pendingQueueCount > 0) {
          Row({ space: 8 }) {
            Text(`离线待发：${this.pendingQueueCount} 条消息等待电脑上线自动送达`)
              .fontSize(12)
              .fontColor($r('app.color.status_warning_fg'))
              .layoutWeight(1)
            Button('立即重发')
              .id('send-queue-flush')
              .fontSize(11)
              .height(28)
              .attributeModifier(pillGlass('secondary'))
              .fontColor($r('app.color.btn_secondary_text'))
              .onClick(() => { this.onRetryQueue(); })
            Button('清空')
              .id('send-queue-clear')
              .fontSize(11)
              .height(28)
              .attributeModifier(pillGlass('dangerSoft'))
              .fontColor($r('app.color.status_danger_fg'))
              .onClick(() => { this.onClearQueue(); })
          }
          .width('100%')
          .padding(10)
          .borderRadius(8)
          .backgroundColor($r('app.color.status_warning_bg'))
        }
      }
      .width('100%')
      .padding(18)
      .borderRadius(22)
      .backgroundColor($r('app.color.card_bg'))
      .border({ width: 0.8, color: $r('app.color.card_border') })
      .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
      .alignItems(HorizontalAlign.Start)

      Column({ space: 10 }) {
        Row() {
          Text('文本与链接收发记录')
            .fontSize(16)
            .fontWeight(FontWeight.Bold)
            .fontColor($r('app.color.text_primary'))
            .layoutWeight(1)
          if (this.inboundMessages.length > 0 || this.sentMessages.length > 0) {
            Button('清空记录')
              .id('inbound-msg-clear')
              .fontSize(12)
              .height(28)
              .attributeModifier(pillGlass('secondary'))
              .fontColor($r('app.color.btn_secondary_text'))
              .onClick(() => { this.onClearAllHistory(); })
          }
        }
        .width('100%')

        if (this.inboundMessages.length === 0 && this.sentMessages.length === 0) {
          Text('暂无收发记录')
            .fontSize(13)
            .fontColor($r('app.color.text_secondary'))
            .width('100%')
        } else {
          ForEach(this.buildCombinedMessages(), (item: CombinedMessageRow) => {
            Column({ space: 6 }) {
              Row({ space: 6 }) {
                Text(item.isInbound
                  ? (item.kind === 'link' ? '电脑发来 · 链接' : '电脑发来 · 文本')
                  : (item.kind === 'link' ? '发往电脑 · 链接' : '发往电脑 · 文本'))
                  .fontSize(10)
                  .fontColor(item.isInbound ? $r('app.color.brand_primary') : $r('app.color.status_success_fg'))
                  .backgroundColor(item.isInbound ? $r('app.color.brand_soft_bg') : $r('app.color.status_success_bg'))
                  .padding({ left: 8, right: 8, top: 2, bottom: 2 })
                  .borderRadius(999)
                Text(`${item.deviceName} · ${formatMessageTime(item.createdAtMs)}`)
                  .fontSize(11)
                  .fontColor($r('app.color.text_secondary'))
                  .layoutWeight(1)
                Button('复制', { type: ButtonType.Capsule })
                  .id('inbound-copy-' + item.key)
                  .fontSize(11)
                  .height(24)
                  .attributeModifier(pillGlass('secondary'))
                  .fontColor($r('app.color.btn_secondary_text'))
                  .onClick(() => { this.onCopyInbound(item.content); })
              }
              .width('100%')
              Text(item.content)
                .fontSize(13)
                .fontColor($r('app.color.text_primary'))
                .width('100%')
                .copyOption(CopyOptions.LocalDevice)
            }
            .width('100%')
            .padding(12)
            .borderRadius(14)
            .backgroundColor($r('app.color.card_subtle_bg'))
            .alignItems(HorizontalAlign.Start)
          }, (item: CombinedMessageRow) => item.key)
        }
      }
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

@Component
export struct SettingsPrivacyView {
  @Prop hasPairing: boolean = false;
  @Prop targetComputerName: string = '';
  @Prop pairedEndpoint: string = '';
  @Prop pairedDeviceId: string = '';
  onOpenQrPair: () => void = () => {};
  onOpenDiagnostics: () => void = () => {};

  @State private themeMode: AppThemeMode = 'system';
  @State private autoScanEnabled: boolean = true;
  @State private autoConnectMode: string = 'defaultOnly';
  @State private backgroundKeepAlive: boolean = false;
  @State private hapticsEnabled: boolean = true;
  @State private autoConnectOptions: AutoConnectOption[] = [];
  @State private discoveryStatus: string = '';
  @State private discoveryFailed: boolean = false;
  @State private savingPreferences: boolean = false;
  @State private devSectionExpanded: boolean = false;
  @State private autoCopyForegroundText: boolean = false;
  @State private autoSendForegroundClipboard: boolean = false;
  @State private autoCopyStatus: string = '';
  @State private autoCopyFailed: boolean = false;
  @State private isDebug: boolean = false;
  private discoveryStatusTimer: number = -1;
  private autoCopyStatusTimer: number = -1;

  private readonly themeOptions: ThemeSegmentOption[] = [
    { mode: 'system', label: '跟随系统' },
    { mode: 'light', label: '浅色（白天）' },
    { mode: 'dark', label: '深色（黑夜）' }
  ];

  aboutToAppear(): void {
    try {
      const context = this.hostContext();
      this.isDebug = context !== undefined && context.applicationInfo.debug === true;
    } catch (_) {
      this.isDebug = false;
    }
    this.autoConnectOptions = createAutoConnectOptions();
    this.loadAllSettings();
  }

  aboutToDisappear(): void {
    this.clearDiscoveryStatusTimer();
    this.clearAutoCopyStatusTimer();
  }

  private clearDiscoveryStatusTimer(): void {
    if (this.discoveryStatusTimer >= 0) {
      clearTimeout(this.discoveryStatusTimer);
      this.discoveryStatusTimer = -1;
    }
  }

  private clearAutoCopyStatusTimer(): void {
    if (this.autoCopyStatusTimer >= 0) {
      clearTimeout(this.autoCopyStatusTimer);
      this.autoCopyStatusTimer = -1;
    }
  }

  private hostContext(): common.Context | undefined {
    return this.getUIContext().getHostContext();
  }

  private async loadAllSettings(): Promise<void> {
    const context = this.hostContext();
    if (context === undefined) {
      return;
    }
    this.themeMode = await loadThemePreference(context);
    const prefs = await loadDiscoveryPreferences(context);
    this.autoScanEnabled = prefs.autoScanEnabled;
    this.autoConnectMode = prefs.autoConnectMode;
    this.backgroundKeepAlive = await loadBackgroundKeepAliveSetting(context);
    this.hapticsEnabled = await loadHapticsSetting(context);
    this.autoCopyForegroundText = await loadForegroundAutoCopySetting(context);
    this.autoSendForegroundClipboard = await loadForegroundAutoSendClipboardSetting(context);
  }

  private async switchTheme(nextMode: AppThemeMode): Promise<void> {
    if (this.themeMode === nextMode) {
      return;
    }
    this.themeMode = nextMode;
    const context = this.hostContext();
    if (context === undefined) {
      return;
    }
    try {
      await saveThemePreference(context, nextMode);
    } catch (_) {
      this.getUIContext().getPromptAction().showToast({ message: '保存外观主题设置失败', duration: 2000 });
    }
  }

  private async persistAutoCopy(enabled: boolean): Promise<void> {
    const context = this.hostContext();
    if (context === undefined) {
      return;
    }
    try {
      await saveForegroundAutoCopySetting(context, enabled);
      this.autoCopyStatus = enabled ? '已开启前台收到电脑文本自动复制到剪贴板。' : '已关闭前台收到电脑文本自动复制到剪贴板。';
      this.autoCopyFailed = false;
    } catch (_) {
      this.autoCopyStatus = '保存剪贴板设置失败，请稍后重试。';
      this.autoCopyFailed = true;
    }
    this.clearAutoCopyStatusTimer();
    this.autoCopyStatusTimer = setTimeout(() => {
      this.autoCopyStatus = '';
      this.autoCopyStatusTimer = -1;
    }, 3500);
  }

  private async persistAutoSendClipboard(enabled: boolean): Promise<void> {
    const context = this.hostContext();
    if (context === undefined) {
      return;
    }
    try {
      await saveForegroundAutoSendClipboardSetting(context, enabled);
      this.autoCopyStatus = enabled ? '已开启剪贴板更新后进入前台自动发往在线电脑。' : '已关闭剪贴板更新后进入前台自动发送。';
      this.autoCopyFailed = false;
    } catch (_) {
      this.autoCopyStatus = '保存剪贴板设置失败，请稍后重试。';
      this.autoCopyFailed = true;
    }
    this.clearAutoCopyStatusTimer();
    this.autoCopyStatusTimer = setTimeout(() => {
      this.autoCopyStatus = '';
      this.autoCopyStatusTimer = -1;
    }, 3500);
  }

  private async persistHapticsEnabled(enabled: boolean): Promise<void> {
    const context = this.hostContext();
    if (context === undefined) {
      return;
    }
    try {
      await saveHapticsSetting(context, enabled);
    } catch (_) {
      this.hapticsEnabled = !enabled;
      this.getUIContext().getPromptAction().showToast({ message: '保存震动触感设置失败，请稍后重试。', duration: 2000 });
    }
  }

  private async persistBackgroundKeepAlive(enabled: boolean): Promise<void> {
    const context = this.hostContext();
    if (context === undefined) {
      return;
    }
    try {
      await saveBackgroundKeepAliveSetting(context, enabled);
      this.discoveryStatus = enabled
        ? '已开启后台保持连接：退回桌面将显示常驻通知并保持在线/可被电脑重连。'
        : '已关闭后台保持连接：退回桌面将自动断开控制连接。';
      this.discoveryFailed = false;
    } catch (_) {
      this.backgroundKeepAlive = !enabled;
      this.discoveryStatus = '保存后台保持连接设置失败，请稍后重试。';
      this.discoveryFailed = true;
    }
    this.scheduleDiscoveryStatusClear();
  }

  private async persist(autoScanEnabled: boolean, mode: string): Promise<void> {
    const context = this.hostContext();
    if (context === undefined || this.savingPreferences) {
      return;
    }
    this.savingPreferences = true;
    const normalized: AutoConnectMode = mode === 'never' || mode === 'allPaired' ? mode : 'defaultOnly';
    try {
      await saveDiscoveryPreferences(context, { autoScanEnabled: autoScanEnabled, autoConnectMode: normalized });
      this.discoveryStatus = '已保存设备发现与自动连接设置。';
      this.discoveryFailed = false;
      this.scheduleDiscoveryStatusClear();
    } catch (_) {
      this.discoveryStatus = '保存设置失败，请稍后重试。';
      this.discoveryFailed = true;
      this.scheduleDiscoveryStatusClear();
    } finally {
      this.savingPreferences = false;
    }
  }

  private scheduleDiscoveryStatusClear(): void {
    if (this.discoveryStatus.length === 0) {
      return;
    }
    this.clearDiscoveryStatusTimer();
    this.discoveryStatusTimer = setTimeout(() => {
      this.discoveryStatus = '';
      this.discoveryStatusTimer = -1;
    }, 3500);
  }

  @Builder
  ThemeSegment(option: ThemeSegmentOption) {
    Button(option.label, { type: ButtonType.Capsule })
      .id(`theme-mode-${option.mode}`)
      .fontSize(12)
      .fontColor(this.themeMode === option.mode ? '#FFFFFF' : $r('app.color.text_primary'))
      .attributeModifier(pillGlass(this.themeMode === option.mode ? 'primary' : 'secondary'))
      .padding({ left: 10, right: 10, top: 9, bottom: 9 })
      .layoutWeight(1)
      .onClick(() => {
        this.switchTheme(option.mode);
      })
  }

  @Builder
  ModeSegment(option: AutoConnectOption) {
    Button(option.label, { type: ButtonType.Capsule })
      .id(`auto-connect-${option.mode}`)
      .fontSize(12)
      .fontColor(this.autoConnectMode === option.mode ? '#FFFFFF' : $r('app.color.text_primary'))
      .attributeModifier(pillGlass(this.autoConnectMode === option.mode ? 'primary' : 'secondary'))
      .padding({ left: 10, right: 10, top: 9, bottom: 9 })
      .layoutWeight(1)
      .onClick(() => {
        if (this.autoConnectMode === option.mode) {
          return;
        }
        this.autoConnectMode = option.mode;
        this.persist(this.autoScanEnabled, option.mode);
      })
  }

  build() {
    Column({ space: 12 }) {
      Column({ space: 10 }) {
        Text('外观与主题')
          .fontSize(16)
          .fontWeight(FontWeight.Bold)
          .fontColor($r('app.color.text_primary'))
          .width('100%')
        Row({ space: 8 }) {
          ForEach(this.themeOptions, (option: ThemeSegmentOption) => {
            this.ThemeSegment(option)
          }, (option: ThemeSegmentOption) => option.mode + '|' + (this.themeMode === option.mode ? '1' : '0'))
        }
        .width('100%')
      }
      .width('100%')
      .padding(18)
      .borderRadius(22)
      .backgroundColor($r('app.color.card_bg'))
      .border({ width: 0.8, color: $r('app.color.card_border') })
      .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
      .alignItems(HorizontalAlign.Start)

      Column({ space: 10 }) {
        Text('当前默认电脑')
          .fontSize(16)
          .fontWeight(FontWeight.Bold)
          .fontColor($r('app.color.text_primary'))
          .width('100%')
        if (!this.hasPairing) {
          Text('暂无已保存的配对电脑。')
            .fontSize(13)
            .fontColor($r('app.color.text_secondary'))
            .width('100%')
          Button('去扫码配对')
            .fontSize(13)
            .height(36)
            .width('100%')
            .attributeModifier(pillGlass('primary'))
            .fontColor('#FFFFFF')
            .onClick(() => { this.onOpenQrPair(); })
        } else {
          Text(this.targetComputerName.length > 0 ? this.targetComputerName : 'Windows 电脑')
            .fontSize(15)
            .fontWeight(FontWeight.Medium)
            .fontColor($r('app.color.text_primary'))
            .width('100%')
          Text(`端点：${this.pairedEndpoint}`)
            .fontSize(12)
            .fontColor($r('app.color.text_secondary'))
            .width('100%')
          Button('扫码添加或更换电脑')
            .fontSize(12)
            .height(32)
            .attributeModifier(pillGlass('secondary'))
            .fontColor($r('app.color.btn_secondary_text'))
            .onClick(() => { this.onOpenQrPair(); })
        }
      }
      .width('100%')
      .padding(18)
      .borderRadius(22)
      .backgroundColor($r('app.color.card_bg'))
      .border({ width: 0.8, color: $r('app.color.card_border') })
      .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
      .alignItems(HorizontalAlign.Start)

      Column({ space: 10 }) {
        Text('设备发现与自动连接')
          .fontSize(16)
          .fontWeight(FontWeight.Bold)
          .fontColor($r('app.color.text_primary'))
          .width('100%')
        Row() {
          Column({ space: 2 }) {
            Text('进入应用自动扫描局域网电脑')
              .fontSize(14)
              .fontColor($r('app.color.text_primary'))
              .width('100%')
            Text('关闭后仍可手动点击「扫描附近电脑」。')
              .fontSize(11)
              .fontColor($r('app.color.text_secondary'))
              .width('100%')
          }
          .alignItems(HorizontalAlign.Start)
          .layoutWeight(1)
          Toggle({ type: ToggleType.Switch, isOn: this.autoScanEnabled })
            .id('auto-scan-toggle')
            .onChange((isOn: boolean) => {
              this.autoScanEnabled = isOn;
              this.persist(isOn, this.autoConnectMode);
            })
        }
        .width('100%')

        Text('自动连接方式')
          .fontSize(13)
          .fontColor($r('app.color.text_primary'))
          .width('100%')
        Row({ space: 8 }) {
          ForEach(this.autoConnectOptions, (option: AutoConnectOption) => {
            this.ModeSegment(option)
          }, (option: AutoConnectOption) => option.mode + '|' + (this.autoConnectMode === option.mode ? '1' : '0'))
        }
        .width('100%')

        Row() {
          Column({ space: 2 }) {
            Text('后台保持连接')
              .fontSize(14)
              .fontColor($r('app.color.text_primary'))
              .width('100%')
            Text('默认关闭。开启后退回桌面仍维持在线与可被电脑重连（断开后仍待命并显示常驻通知，关闭开关或撤销全部配对后停止）。')
              .fontSize(11)
              .fontColor($r('app.color.text_secondary'))
              .width('100%')
          }
          .alignItems(HorizontalAlign.Start)
          .layoutWeight(1)
          Toggle({ type: ToggleType.Switch, isOn: this.backgroundKeepAlive })
            .id('background-keep-alive-toggle')
            .onChange((isOn: boolean) => {
              if (this.backgroundKeepAlive === isOn) {
                return;
              }
              this.backgroundKeepAlive = isOn;
              this.persistBackgroundKeepAlive(isOn);
            })
        }
        .width('100%')

        Text(this.discoveryStatus.length > 0
          ? this.discoveryStatus
          : '仅默认连接设备：仅当默认连接设备在线时自动连接。')
          .id('discovery-settings-status')
          .fontSize(11)
          .fontColor(this.discoveryFailed ? $r('app.color.status_danger_fg') : $r('app.color.text_secondary'))
          .width('100%')
      }
      .width('100%')
      .padding(18)
      .borderRadius(22)
      .backgroundColor($r('app.color.card_bg'))
      .border({ width: 0.8, color: $r('app.color.card_border') })
      .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
      .alignItems(HorizontalAlign.Start)

      Column({ space: 10 }) {
        Text('消息与剪贴板')
          .fontSize(16)
          .fontWeight(FontWeight.Bold)
          .fontColor($r('app.color.text_primary'))
          .width('100%')
        Row() {
          Column({ space: 2 }) {
            Text('前台收到电脑文本自动复制到剪贴板')
              .fontSize(14)
              .fontColor($r('app.color.text_primary'))
              .width('100%')
            Text('开启后前台收到消息自动写入本机剪贴板')
              .fontSize(11)
              .fontColor($r('app.color.text_secondary'))
              .width('100%')
          }
          .alignItems(HorizontalAlign.Start)
          .layoutWeight(1)
          Toggle({ type: ToggleType.Switch, isOn: this.autoCopyForegroundText })
            .id('auto-copy-foreground-toggle')
            .onChange((isOn: boolean) => {
              if (this.autoCopyForegroundText === isOn) {
                return;
              }
              this.autoCopyForegroundText = isOn;
              this.persistAutoCopy(isOn);
            })
        }
        .width('100%')
        Row() {
          Column({ space: 2 }) {
            Text('剪贴板更新后进入前台自动发送至电脑')
              .fontSize(14)
              .fontColor($r('app.color.text_primary'))
              .width('100%')
            Text('外部复制后切回前台，底部弹出 5 秒确认弹窗')
              .fontSize(11)
              .fontColor($r('app.color.text_secondary'))
              .width('100%')
          }
          .alignItems(HorizontalAlign.Start)
          .layoutWeight(1)
          Toggle({ type: ToggleType.Switch, isOn: this.autoSendForegroundClipboard })
            .id('auto-send-foreground-clipboard-toggle')
            .onChange((isOn: boolean) => {
              if (this.autoSendForegroundClipboard === isOn) {
                return;
              }
              this.autoSendForegroundClipboard = isOn;
              this.persistAutoSendClipboard(isOn);
            })
        }
        .width('100%')
        if (this.autoCopyStatus.length > 0) {
          Text(this.autoCopyStatus)
            .id('auto-copy-settings-status')
            .fontSize(11)
            .fontColor(this.autoCopyFailed ? $r('app.color.status_danger_fg') : $r('app.color.text_secondary'))
            .width('100%')
        }
      }
      .width('100%')
      .padding(18)
      .borderRadius(22)
      .backgroundColor($r('app.color.card_bg'))
      .border({ width: 0.8, color: $r('app.color.card_border') })
      .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
      .alignItems(HorizontalAlign.Start)

      Column({ space: 10 }) {
        Text('触感反馈')
          .fontSize(16)
          .fontWeight(FontWeight.Bold)
          .fontColor($r('app.color.text_primary'))
          .width('100%')
        Row() {
          Column({ space: 2 }) {
            Text('操作震动触感反馈')
              .fontSize(14)
              .fontColor($r('app.color.text_primary'))
              .width('100%')
            Text('默认开启。用于 PPT 翻页、触控板点击与滚轮刻度；需同时开启系统「设置 → 声音和振动 → 系统触感反馈」。')
              .fontSize(11)
              .fontColor($r('app.color.text_secondary'))
              .width('100%')
          }
          .alignItems(HorizontalAlign.Start)
          .layoutWeight(1)
          Toggle({ type: ToggleType.Switch, isOn: this.hapticsEnabled })
            .id('haptics-enabled-toggle')
            .onChange((isOn: boolean) => {
              if (this.hapticsEnabled === isOn) {
                return;
              }
              this.hapticsEnabled = isOn;
              this.persistHapticsEnabled(isOn);
            })
        }
        .width('100%')
      }
      .width('100%')
      .padding(18)
      .borderRadius(22)
      .backgroundColor($r('app.color.card_bg'))
      .border({ width: 0.8, color: $r('app.color.card_border') })
      .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
      .alignItems(HorizontalAlign.Start)

      Column({ space: 6 }) {
        Text('隐私与本地直连说明')
          .fontSize(14)
          .fontWeight(FontWeight.Medium)
          .fontColor($r('app.color.text_primary'))
          .width('100%')
        Text('全程仅局域网 TLS 1.3 直连，不经云端中转；剪贴板双向同步默认关闭。')
          .fontSize(12)
          .fontColor($r('app.color.text_secondary'))
          .width('100%')
      }
      .width('100%')
      .padding(18)
      .borderRadius(22)
      .backgroundColor($r('app.color.card_bg'))
      .border({ width: 0.8, color: $r('app.color.card_border') })
      .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
      .alignItems(HorizontalAlign.Start)

      if (this.isDebug) {
        Column({ space: 8 }) {
          Row() {
            Text('开发者与实验诊断')
              .fontSize(14)
              .fontWeight(FontWeight.Medium)
              .fontColor($r('app.color.text_primary'))
              .layoutWeight(1)
            Text(this.devSectionExpanded ? '收起 ▲' : '展开 ▼')
              .fontSize(12)
              .fontColor($r('app.color.text_secondary'))
          }
          .width('100%')
          .onClick(() => { this.devSectionExpanded = !this.devSectionExpanded; })

          if (this.devSectionExpanded) {
            Text('用于网络连通性自检、信任上下文验证与吞吐量基准实验（仅 Debug 构建可见）。')
              .fontSize(12)
              .fontColor($r('app.color.text_secondary'))
              .width('100%')
            Button('进入开发者与实验诊断')
              .id('settings-open-diagnostics')
              .fontSize(13)
              .width('100%')
              .attributeModifier(pillGlass('secondary'))
              .fontColor($r('app.color.btn_secondary_text'))
              .onClick(() => { this.onOpenDiagnostics(); })
          }
        }
        .width('100%')
        .padding(18)
        .borderRadius(22)
        .backgroundColor($r('app.color.card_bg'))
        .border({ width: 0.8, color: $r('app.color.card_border') })
        .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
        .alignItems(HorizontalAlign.Start)
      }
    }
    .width('100%')
    .padding(16)
    .alignItems(HorizontalAlign.Start)
  }
}
