/**
 * @file 无线触控与 PPT 遥控专页（H3）。
 * 三段式模板与接收/发送专页完全一致：目标电脑头部 -> 遥控分区。
 * 协议：复用已认证的 WSS /v1/control 通道，下发 remote_input 帧（move / scroll / click / key），
 * 接收 remote_control_state 帧驱动授权状态指示，所有发包都经过 ControlChannelManager 统一限幅。
 */
import { TargetComputerHeaderCard } from './TabsAndDetailViews';
import { pillGlass } from './ImmersiveGlass';
import { playHaptic } from '../services/HapticsService';
import {
  controlChannelManager,
  RemoteControlStateListener,
  RemoteControlStateSnapshot,
  RemoteKeyAction,
  RemoteMouseButton
} from '../discovery/ControlChannelManager';

const moveSensitivity = 1.4;
const scrollSensitivity = 3.0;
const trackpadFlushMs = 24;

@Component
export struct RemoteControlView {
  @Prop hasPairing: boolean = false;
  @Prop targetComputerName: string = '';
  @Prop isTargetOnline: boolean = false;
  @Prop needsRepairing: boolean = false;
  @Prop @Watch('onPairedDeviceChanged') pairedDeviceId: string = '';
  onGoManageDevices: () => void = () => {};
  onGoQrPair: () => void = () => {};
  @State private remoteEnabled: boolean = false;
  @State private remoteReason: string = '';
  @State private touchpadActive: boolean = false;

  private flushTimer: number = -1;
  private lastPanX: number = 0;
  private lastPanY: number = 0;
  private pendingMoveDx: number = 0;
  private pendingMoveDy: number = 0;
  private pendingScrollDy: number = 0;
  private scrollGesture: boolean = false;
  private remoteStateListener: RemoteControlStateListener = (snapshot: RemoteControlStateSnapshot) => {
    if (snapshot.deviceId === this.pairedDeviceId) {
      this.remoteEnabled = snapshot.enabled;
      this.remoteReason = snapshot.reason;
    }
  };

  aboutToAppear(): void {
    controlChannelManager().subscribeRemoteControlState(this.remoteStateListener);
    this.refreshRemoteState();
  }

  aboutToDisappear(): void {
    controlChannelManager().unsubscribeRemoteControlState(this.remoteStateListener);
    if (this.flushTimer >= 0) {
      clearTimeout(this.flushTimer);
      this.flushTimer = -1;
    }
    this.pendingMoveDx = 0;
    this.pendingMoveDy = 0;
    this.pendingScrollDy = 0;
  }

  onPairedDeviceChanged(): void {
    this.refreshRemoteState();
  }

  private refreshRemoteState(): void {
    if (this.pairedDeviceId.length === 0) {
      this.remoteEnabled = false;
      this.remoteReason = '';
      return;
    }
    const snapshot: RemoteControlStateSnapshot = controlChannelManager().getRemoteControlState(this.pairedDeviceId);
    this.remoteEnabled = snapshot.enabled;
    this.remoteReason = snapshot.reason;
  }

  private canControl(): boolean {
    return this.hasPairing && this.isTargetOnline && this.remoteEnabled && this.pairedDeviceId.length > 0;
  }

  private statusTitle(): string {
    if (!this.hasPairing) {
      return '尚未配对电脑';
    }
    if (!this.isTargetOnline) {
      return '电脑离线，请先连接后再遥控';
    }
    if (this.remoteEnabled) {
      return '已授权允许控制';
    }
    return '等待电脑端开启遥控授权';
  }

  private statusForeground(): ResourceColor {
    if (this.canControl()) {
      return $r('app.color.status_success_fg');
    }
    if (this.hasPairing && this.isTargetOnline) {
      return $r('app.color.status_warning_fg');
    }
    return $r('app.color.text_secondary');
  }

  private statusBackground(): ResourceColor {
    if (this.canControl()) {
      return $r('app.color.status_success_bg');
    }
    if (this.hasPairing && this.isTargetOnline) {
      return $r('app.color.status_warning_bg');
    }
    return $r('app.color.card_subtle_bg');
  }

  private statusDotColor(): ResourceColor {
    if (this.canControl()) {
      return $r('app.color.online_dot');
    }
    if (this.hasPairing && this.isTargetOnline) {
      return $r('app.color.status_warning_fg');
    }
    return '#9CA3AF';
  }

  /** 单指 / 双指统一入口：起手时按触点数判定移动或滚动。 */
  private beginPan(event: GestureEvent): void {
    this.lastPanX = 0;
    this.lastPanY = 0;
    this.pendingMoveDx = 0;
    this.pendingMoveDy = 0;
    this.pendingScrollDy = 0;
    this.scrollGesture = event.fingerList.length >= 2;
    this.touchpadActive = this.canControl();
  }

  private updatePan(event: GestureEvent): void {
    if (!this.canControl()) {
      return;
    }
    const deltaX: number = event.offsetX - this.lastPanX;
    const deltaY: number = event.offsetY - this.lastPanY;
    this.lastPanX = event.offsetX;
    this.lastPanY = event.offsetY;
    if (event.fingerList.length >= 2 && !this.scrollGesture) {
      this.scrollGesture = true;
      this.pendingMoveDx = 0;
      this.pendingMoveDy = 0;
    }
    if (this.scrollGesture) {
      this.pendingScrollDy += deltaY * scrollSensitivity;
    } else {
      this.pendingMoveDx += deltaX * moveSensitivity;
      this.pendingMoveDy += deltaY * moveSensitivity;
    }
    this.scheduleFlush();
  }

  private endPan(): void {
    this.touchpadActive = false;
    if (this.flushTimer >= 0) {
      clearTimeout(this.flushTimer);
      this.flushTimer = -1;
    }
    this.flushPending();
    this.scrollGesture = false;
  }

  private scheduleFlush(): void {
    if (this.flushTimer >= 0) {
      return;
    }
    this.flushTimer = setTimeout(() => {
      this.flushTimer = -1;
      this.flushPending();
    }, trackpadFlushMs);
  }

  private flushPending(): void {
    if (!this.canControl()) {
      this.pendingMoveDx = 0;
      this.pendingMoveDy = 0;
      this.pendingScrollDy = 0;
      return;
    }
    if (this.scrollGesture) {
      const scrollDy: number = Math.round(this.pendingScrollDy);
      this.pendingScrollDy = 0;
      if (scrollDy !== 0) {
        controlChannelManager().sendRemoteScroll(this.pairedDeviceId, scrollDy);
      }
      return;
    }
    const dx: number = Math.round(this.pendingMoveDx);
    const dy: number = Math.round(this.pendingMoveDy);
    this.pendingMoveDx = 0;
    this.pendingMoveDy = 0;
    if (dx !== 0 || dy !== 0) {
      controlChannelManager().sendRemoteMove(this.pairedDeviceId, dx, dy);
    }
  }

  private handleTap(): void {
    if (!this.canControl()) {
      return;
    }
    playHaptic('tapSoft');
    controlChannelManager().sendRemoteClick(this.pairedDeviceId, 'left');
  }

  private sendClick(button: RemoteMouseButton): void {
    if (!this.canControl()) {
      return;
    }
    playHaptic('tapSoft');
    controlChannelManager().sendRemoteClick(this.pairedDeviceId, button);
  }

  private sendKey(action: RemoteKeyAction): void {
    if (!this.canControl()) {
      return;
    }
    if (action === 'ppt_prev' || action === 'ppt_next' || action === 'ppt_start') {
      playHaptic('pptStep');
    } else if (action === 'ppt_black' || action === 'ppt_exit') {
      playHaptic('pptAlert');
    } else {
      playHaptic('tabTick');
    }
    controlChannelManager().sendRemoteKey(this.pairedDeviceId, action);
  }

  @Builder
  private statusBar() {
    Row({ space: 10 }) {
      Circle()
        .width(8)
        .height(8)
        .fill(this.statusDotColor())
      Column({ space: 3 }) {
        Text(this.statusTitle())
          .fontSize(13)
          .fontWeight(FontWeight.Medium)
          .fontColor(this.statusForeground())
        if (this.remoteReason === 'uipi_blocked') {
          Text('当前目标窗口为管理员权限，系统已按安全策略拦截输入')
            .fontSize(11)
            .fontColor($r('app.color.text_secondary'))
        } else if (this.hasPairing && this.isTargetOnline && !this.remoteEnabled) {
          Text('请在电脑端「无线触控与 PPT 遥控」开关中允许本机控制')
            .fontSize(11)
            .fontColor($r('app.color.text_secondary'))
        }
      }
      .alignItems(HorizontalAlign.Start)
      .layoutWeight(1)
    }
    .width('100%')
    .padding({ left: 14, right: 14, top: 10, bottom: 10 })
    .borderRadius(14)
    .backgroundColor(this.statusBackground())
    .alignItems(VerticalAlign.Center)
  }

  @Builder
  private touchpadArea() {
    Stack({ alignContent: Alignment.Center }) {
      Column({ space: 6 }) {
        Text('单指滑动移动光标 · 轻点左键')
          .fontSize(13)
          .fontWeight(FontWeight.Medium)
          .fontColor($r('app.color.text_secondary'))
        Text('双指上下滑动滚动页面')
          .fontSize(11)
          .fontColor($r('app.color.text_muted'))
      }
      .alignItems(HorizontalAlign.Center)
      .opacity(this.canControl() ? 0.5 : 0.9)

      if (this.touchpadActive) {
        Circle()
          .width(52)
          .height(52)
          .fill($r('app.color.brand_soft_bg'))
          .opacity(0.5)
      }
    }
    .width('100%')
    .height(240)
    .borderRadius(24)
    .backgroundColor($r('app.color.card_subtle_bg'))
    .border({ width: 0.8, color: $r('app.color.card_border') })
    .backgroundBlurStyle(BlurStyle.COMPONENT_THIN)
    .opacity(this.canControl() ? 1.0 : 0.5)
    .gesture(
      GestureGroup(GestureMode.Parallel,
        TapGesture({ count: 1, fingers: 1 })
          .onAction(() => this.handleTap()),
        PanGesture({ fingers: 1, direction: PanDirection.All, distance: 2 })
          .onActionStart((event: GestureEvent) => this.beginPan(event))
          .onActionUpdate((event: GestureEvent) => this.updatePan(event))
          .onActionEnd(() => this.endPan())
          .onActionCancel(() => this.endPan())
      )
    )
  }

  @Builder
  private mouseButtons() {
    Row({ space: 10 }) {
      Button('左键', { type: ButtonType.Capsule })
        .layoutWeight(1)
        .height(40)
        .fontSize(14)
        .attributeModifier(this.canControl() ? pillGlass('secondary') : pillGlass('disabled'))
        .fontColor(this.canControl() ? $r('app.color.btn_secondary_text') : $r('app.color.btn_disabled_text'))
        .enabled(this.canControl())
        .onClick(() => this.sendClick('left'))
      Button('双击', { type: ButtonType.Capsule })
        .layoutWeight(1)
        .height(40)
        .fontSize(14)
        .attributeModifier(this.canControl() ? pillGlass('secondary') : pillGlass('disabled'))
        .fontColor(this.canControl() ? $r('app.color.btn_secondary_text') : $r('app.color.btn_disabled_text'))
        .enabled(this.canControl())
        .onClick(() => this.sendClick('double_left'))
      Button('右键', { type: ButtonType.Capsule })
        .layoutWeight(1)
        .height(40)
        .fontSize(14)
        .attributeModifier(this.canControl() ? pillGlass('secondary') : pillGlass('disabled'))
        .fontColor(this.canControl() ? $r('app.color.btn_secondary_text') : $r('app.color.btn_disabled_text'))
        .enabled(this.canControl())
        .onClick(() => this.sendClick('right'))
    }
    .width('100%')
  }

  @Builder
  private touchpadCard() {
    Column({ space: 10 }) {
      Row({ space: 8 }) {
        Text('无线触控板')
          .fontSize(16)
          .fontWeight(FontWeight.Bold)
          .fontColor($r('app.color.text_primary'))
        Text('相对移动 / 滚动 / 点击')
          .fontSize(11)
          .fontColor($r('app.color.text_muted'))
      }
      .width('100%')
      .alignItems(VerticalAlign.Bottom)

      this.touchpadArea()
      this.mouseButtons()
    }
    .width('100%')
    .padding(18)
    .backgroundColor($r('app.color.card_bg'))
    .borderRadius(22)
    .border({ width: 0.8, color: $r('app.color.card_border') })
    .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
    .alignItems(HorizontalAlign.Start)
  }

  @Builder
  private presentationCard() {
    Column({ space: 10 }) {
      Row({ space: 8 }) {
        Text('PPT 翻页器')
          .fontSize(16)
          .fontWeight(FontWeight.Bold)
          .fontColor($r('app.color.text_primary'))
        Text('答辩现场盲按也顺手')
          .fontSize(11)
          .fontColor($r('app.color.text_muted'))
      }
      .width('100%')
      .alignItems(VerticalAlign.Bottom)

      Row({ space: 12 }) {
        Button('上一页', { type: ButtonType.Capsule })
          .layoutWeight(1)
          .height(72)
          .fontSize(17)
          .fontWeight(FontWeight.Medium)
          .attributeModifier(this.canControl() ? pillGlass('secondary') : pillGlass('disabled'))
          .fontColor(this.canControl() ? $r('app.color.btn_secondary_text') : $r('app.color.btn_disabled_text'))
          .enabled(this.canControl())
          .onClick(() => this.sendKey('ppt_prev'))
        Button('下一页', { type: ButtonType.Capsule })
          .layoutWeight(1.6)
          .height(72)
          .fontSize(19)
          .fontWeight(FontWeight.Bold)
          .attributeModifier(this.canControl() ? pillGlass('primary') : pillGlass('disabled'))
          .fontColor(this.canControl() ? '#FFFFFF' : $r('app.color.btn_disabled_text'))
          .enabled(this.canControl())
          .onClick(() => this.sendKey('ppt_next'))
      }
      .width('100%')

      Row({ space: 10 }) {
        Button('全屏放映', { type: ButtonType.Capsule })
          .layoutWeight(1)
          .height(44)
          .fontSize(12)
          .attributeModifier(this.canControl() ? pillGlass('secondary') : pillGlass('disabled'))
          .fontColor(this.canControl() ? $r('app.color.btn_secondary_text') : $r('app.color.btn_disabled_text'))
          .enabled(this.canControl())
          .onClick(() => this.sendKey('ppt_start'))
        Button('黑屏暂停', { type: ButtonType.Capsule })
          .layoutWeight(1)
          .height(44)
          .fontSize(12)
          .attributeModifier(this.canControl() ? pillGlass('secondary') : pillGlass('disabled'))
          .fontColor(this.canControl() ? $r('app.color.btn_secondary_text') : $r('app.color.btn_disabled_text'))
          .enabled(this.canControl())
          .onClick(() => this.sendKey('ppt_black'))
        Button('退出放映', { type: ButtonType.Capsule })
          .layoutWeight(1)
          .height(44)
          .fontSize(12)
          .attributeModifier(this.canControl() ? pillGlass('dangerSoft') : pillGlass('disabled'))
          .fontColor(this.canControl() ? $r('app.color.status_danger_fg') : $r('app.color.btn_disabled_text'))
          .enabled(this.canControl())
          .onClick(() => this.sendKey('ppt_exit'))
      }
      .width('100%')
    }
    .width('100%')
    .padding(18)
    .backgroundColor($r('app.color.card_bg'))
    .borderRadius(22)
    .border({ width: 0.8, color: $r('app.color.card_border') })
    .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
    .alignItems(HorizontalAlign.Start)
  }

  @Builder
  private mediaCard() {
    Column({ space: 10 }) {
      Row({ space: 8 }) {
        Text('媒体与音量')
          .fontSize(16)
          .fontWeight(FontWeight.Bold)
          .fontColor($r('app.color.text_primary'))
        Text('远程控制电脑播放器')
          .fontSize(11)
          .fontColor($r('app.color.text_muted'))
      }
      .width('100%')
      .alignItems(VerticalAlign.Bottom)

      Row({ space: 10 }) {
        Button('上一曲', { type: ButtonType.Capsule })
          .layoutWeight(1)
          .height(52)
          .fontSize(14)
          .attributeModifier(this.canControl() ? pillGlass('cardOutline') : pillGlass('disabled'))
          .fontColor(this.canControl() ? $r('app.color.text_primary') : $r('app.color.btn_disabled_text'))
          .enabled(this.canControl())
          .onClick(() => this.sendKey('media_prev'))
        Button('播放 / 暂停', { type: ButtonType.Capsule })
          .layoutWeight(1.4)
          .height(52)
          .fontSize(14)
          .fontWeight(FontWeight.Medium)
          .attributeModifier(this.canControl() ? pillGlass('secondary') : pillGlass('disabled'))
          .fontColor(this.canControl() ? $r('app.color.btn_secondary_text') : $r('app.color.btn_disabled_text'))
          .enabled(this.canControl())
          .onClick(() => this.sendKey('media_play_pause'))
        Button('下一曲', { type: ButtonType.Capsule })
          .layoutWeight(1)
          .height(52)
          .fontSize(14)
          .attributeModifier(this.canControl() ? pillGlass('cardOutline') : pillGlass('disabled'))
          .fontColor(this.canControl() ? $r('app.color.text_primary') : $r('app.color.btn_disabled_text'))
          .enabled(this.canControl())
          .onClick(() => this.sendKey('media_next'))
      }
      .width('100%')

      Row({ space: 10 }) {
        Button('音量 -', { type: ButtonType.Capsule })
          .layoutWeight(1)
          .height(52)
          .fontSize(14)
          .attributeModifier(this.canControl() ? pillGlass('cardOutline') : pillGlass('disabled'))
          .fontColor(this.canControl() ? $r('app.color.text_primary') : $r('app.color.btn_disabled_text'))
          .enabled(this.canControl())
          .onClick(() => this.sendKey('vol_down'))
        Button('静音', { type: ButtonType.Capsule })
          .layoutWeight(1)
          .height(52)
          .fontSize(14)
          .attributeModifier(this.canControl() ? pillGlass('cardOutline') : pillGlass('disabled'))
          .fontColor(this.canControl() ? $r('app.color.text_primary') : $r('app.color.btn_disabled_text'))
          .enabled(this.canControl())
          .onClick(() => this.sendKey('vol_mute'))
        Button('音量 +', { type: ButtonType.Capsule })
          .layoutWeight(1)
          .height(52)
          .fontSize(14)
          .attributeModifier(this.canControl() ? pillGlass('cardOutline') : pillGlass('disabled'))
          .fontColor(this.canControl() ? $r('app.color.text_primary') : $r('app.color.btn_disabled_text'))
          .enabled(this.canControl())
          .onClick(() => this.sendKey('vol_up'))
      }
      .width('100%')
    }
    .width('100%')
    .padding(18)
    .backgroundColor($r('app.color.card_bg'))
    .borderRadius(22)
    .border({ width: 0.8, color: $r('app.color.card_border') })
    .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
    .alignItems(HorizontalAlign.Start)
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

      if (this.hasPairing) {
        this.statusBar()
        this.touchpadCard()
        this.presentationCard()
        this.mediaCard()
      }
    }
    .width('100%')
    .padding(16)
    .alignItems(HorizontalAlign.Start)
  }
}
