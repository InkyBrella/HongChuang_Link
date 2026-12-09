import { common } from '@kit.AbilityKit';
import { AutoConnectOption, createAutoConnectOptions, SendDraft } from '../model/FrontendModels';
import {
  AutoConnectMode,
  loadDiscoveryPreferences,
  saveDiscoveryPreferences
} from '../services/DiscoveryUiBridge';

@Component
export struct SendConfirmView {
  @Link draft: SendDraft;
  @Prop hasPairing: boolean = false;
  @Prop pairedEndpoint: string = '';
  onPasteSuccess: () => void = () => {};
  onPasteDeny: () => void = () => {};
  onSendDraft: () => void = () => {};
  onClearDraft: () => void = () => {};

  build() {
    Column({ space: 12 }) {
      Text(this.hasPairing ? '目标电脑：' + this.pairedEndpoint : '尚未配对电脑，请先完成扫码配对')
        .fontSize(14)
        .fontColor(this.hasPairing ? '#333333' : '#D93026')
        .width('100%')
      PasteButton({ icon: PasteIconStyle.LINES, text: PasteDescription.PASTE, buttonType: ButtonType.Capsule })
        .padding({ left: 16, right: 16, top: 10, bottom: 10 })
        .onClick((_event: ClickEvent, result: PasteButtonOnClickResult) => {
          if (result === PasteButtonOnClickResult.SUCCESS) {
            this.onPasteSuccess();
          } else {
            this.onPasteDeny();
          }
        })
      Column({ space: 6 }) {
        Text('来源：' + (this.draft.sourceLabel.length > 0 ? this.draft.sourceLabel : '未选择')).fontSize(12).fontColor('#999999').width('100%')
        Text('标题：' + (this.draft.title.length > 0 ? this.draft.title : '暂无草稿')).fontSize(13).fontColor('#333333').width('100%')
        if (this.draft.sizeText.length > 0) {
          Text('大小：' + this.draft.sizeText).fontSize(12).fontColor('#999999').width('100%')
        }
        TextArea({ text: this.draft.content, placeholder: '在此输入或编辑要发送的文本内容' })
          .fontSize(13)
          .height(90)
          .width('100%')
          .onChange((value: string) => { this.draft.content = value; })
        if (this.draft.statusMessage.length > 0) {
          Text(this.draft.statusMessage)
            .fontSize(12)
            .fontColor(this.draft.sendStatus === 'failed' ? '#D93026' : '#0A59F7')
            .width('100%')
        }
      }
      .width('100%')
      .padding(10)
      .borderRadius(8)
      .backgroundColor('#F7F8FA')
      Row({ space: 8 }) {
        Button('清空草稿').fontSize(13).layoutWeight(1).backgroundColor('#E8EAED').fontColor('#333333').onClick(() => { this.onClearDraft(); })
        Button('确认发送').id('send-confirm-submit').fontSize(13).layoutWeight(1).onClick(() => { this.onSendDraft(); })
      }
      .width('100%')
    }
    .width('100%')
    .padding(12)
  }
}

@Component
export struct SettingsPrivacyView {
  @Prop hasPairing: boolean = false;
  @Prop pairedEndpoint: string = '';
  @Prop pairedDeviceId: string = '';
  onOpenPair: () => void = () => {};
  onOpenDiagnostics: () => void = () => {};

  @State private autoScanEnabled: boolean = true;
  @State private autoConnectMode: string = 'defaultOnly';
  @State private autoConnectOptions: AutoConnectOption[] = [];
  @State private discoveryStatus: string = '';
  @State private discoveryFailed: boolean = false;
  @State private savingPreferences: boolean = false;
  private discoveryStatusTimer: number = -1;

  aboutToAppear(): void {
    this.autoConnectOptions = createAutoConnectOptions();
    this.loadDiscovery();
  }

  aboutToDisappear(): void {
    this.clearDiscoveryStatusTimer();
  }

  private clearDiscoveryStatusTimer(): void {
    if (this.discoveryStatusTimer >= 0) {
      clearTimeout(this.discoveryStatusTimer);
      this.discoveryStatusTimer = -1;
    }
  }

  private hostContext(): common.Context | undefined {
    return this.getUIContext().getHostContext();
  }

  private async loadDiscovery(): Promise<void> {
    const context = this.hostContext();
    if (context === undefined) {
      return;
    }
    const prefs = await loadDiscoveryPreferences(context);
    this.autoScanEnabled = prefs.autoScanEnabled;
    this.autoConnectMode = prefs.autoConnectMode;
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
  ModeSegment(option: AutoConnectOption) {
    Text(option.label)
      .id(`auto-connect-${option.mode}`)
      .fontSize(12)
      .fontColor(this.autoConnectMode === option.mode ? '#FFFFFF' : '#182431')
      .backgroundColor(this.autoConnectMode === option.mode ? '#0A59F7' : '#F0F2F5')
      .padding({ left: 10, right: 10, top: 8, bottom: 8 })
      .borderRadius(8)
      .layoutWeight(1)
      .textAlign(TextAlign.Center)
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
      Text('已配对设备').fontSize(14).fontColor('#666666').width('100%')
      if (!this.hasPairing) {
        Text('暂无已保存的配对电脑。').fontSize(13).fontColor('#999999').width('100%')
        Button('去扫码配对')
          .fontSize(13)
          .height(34)
          .width('100%')
          .onClick(() => { this.onOpenPair(); })
      } else {
        Column({ space: 6 }) {
          Text('Windows 电脑').fontSize(14).fontColor('#333333').width('100%')
          Text(this.pairedEndpoint).fontSize(11).fontColor('#999999').width('100%')
          Text('设备 ID：' + this.pairedDeviceId).fontSize(11).fontColor('#999999').width('100%')
          Button('重新扫码更换')
            .fontSize(12)
            .height(30)
            .backgroundColor('#FDE8E4')
            .fontColor('#D93026')
            .onClick(() => { this.onOpenPair(); })
        }
        .width('100%')
        .alignItems(HorizontalAlign.Start)
        .padding({ top: 6, bottom: 6 })
      }

      Column({ space: 10 }) {
        Text('设备发现与自动连接').fontSize(14).fontColor('#666666').width('100%')
        Row() {
          Column({ space: 2 }) {
            Text('进入应用自动扫描局域网电脑').fontSize(14).fontColor('#333333').width('100%')
            Text('关闭后仍可手动点击「扫描附近电脑」。').fontSize(11).fontColor('#999999').width('100%')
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

        Text('自动连接方式').fontSize(13).fontColor('#333333').width('100%')
        Row({ space: 8 }) {
          ForEach(this.autoConnectOptions, (option: AutoConnectOption) => {
            this.ModeSegment(option)
          }, (option: AutoConnectOption) => option.mode + '|' + (this.autoConnectMode === option.mode ? '1' : '0'))
        }
        .width('100%')

        Text(this.discoveryStatus.length > 0
          ? this.discoveryStatus
          : '仅默认设备：仅当默认电脑在线时自动连接。')
          .id('discovery-settings-status')
          .fontSize(11)
          .fontColor(this.discoveryFailed ? '#D93026' : '#999999')
          .width('100%')
      }
      .width('100%')
      .padding(12)
      .borderRadius(8)
      .backgroundColor('#F7F8FA')
      .alignItems(HorizontalAlign.Start)

      Text('隐私说明').fontSize(14).fontColor('#666666').width('100%')
      Text('本应用仅在局域网内传输数据，剪贴板读取需你主动点击粘贴按钮触发；不收集、不上传任何内容。')
        .fontSize(12)
        .fontColor('#999999')
        .width('100%')
      Button('打开开发诊断（HTTPS/WSS 探针）')
        .id('settings-open-diagnostics')
        .fontSize(13)
        .width('100%')
        .backgroundColor('#E8EAED')
        .fontColor('#333333')
        .onClick(() => { this.onOpenDiagnostics(); })
    }
    .width('100%')
    .padding(12)
  }
}
