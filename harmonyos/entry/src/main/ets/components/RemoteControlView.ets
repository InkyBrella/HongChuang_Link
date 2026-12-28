/**
 * @file 无线触控与 PPT 遥控专页（H3）。
 * 三段式模板与接收/发送专页完全一致：目标电脑头部 -> 遥控分区。
 * 协议：复用已认证的 WSS /v1/control 通道，下发 remote_input 帧（move / scroll / click / key），
 * 接收 remote_control_state 帧驱动授权状态指示，所有发包都经过 ControlChannelManager 统一限幅。
 */
import { componentUtils } from '@kit.ArkUI';
import { TargetComputerHeaderCard } from './TabsAndDetailViews';
import { pillGlass } from './ImmersiveGlass';
import { playHaptic } from '../services/HapticsService';
import { isAbilityInBackground } from '../services/BackgroundTransferService';
import {
  controlChannelManager,
  RemoteControlStateListener,
  RemoteControlStateSnapshot,
  RemoteKeyAction,
  RemoteMouseButton
} from '../discovery/ControlChannelManager';

const moveSensitivity = 1.4;
const railScrollSensitivity = 4.0;
const railHapticStep = 120;
const wheelHalfSlots = 9;
const wheelRadiusRatio = 98 / 240; // 保持圆柱滚轮在竖条内的上下留白比例一致
const minWheelRadiusVp = 98;
const defaultTouchpadSideVp = 240;
const wheelSlots: number[] = [-9, -8, -7, -6, -5, -4, -3, -2, -1, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9];
const trackpadFlushMs = 24;
const trackpadPanDistanceVp = 4;
const tapMaxTravelSqVp = 36; // 6 vp 半径内视为静止轻点；超过即判定为移动，松手绝不触发点击
const tapMaxDurationMs = 380;
const doubleTapGapMs = 250; // 第 1 下轻点抬起后，等待第 2 下落指触发双击或双击拖拽的时间窗
const tapHoldDragActivateMs = 180; // 双击第 2 下按住超过 180ms（或移动 >= 4vp）即锁定左键进入拖拽
const longPressRightClickMs = 500; // 单指静止长按 500ms 触发一次鼠标右键

@Component
export struct RemoteControlView {
  @Prop hasPairing: boolean = false;
  @Prop targetComputerName: string = '';
  @Prop @Watch('onAvailabilityChanged') isTargetOnline: boolean = false;
  @Prop needsRepairing: boolean = false;
  @Prop @Watch('onPairedDeviceChanged') pairedDeviceId: string = '';
  onGoManageDevices: () => void = () => {};
  onGoQrPair: () => void = () => {};
  onScrollLockChange: (locked: boolean) => void = () => {};
  @State private remoteEnabled: boolean = false;
  @State private remoteReason: string = '';
  @State private touchpadActive: boolean = false;
  @State private touchpadDragging: boolean = false;
  @State private leftButtonPressed: boolean = false;
  @State private activeScrollSide: string = '';
  @State private leftWheelPhase: number = 0;
  @State private rightWheelPhase: number = 0;
  @State private touchpadSideVp: number = defaultTouchpadSideVp;

  private flushTimer: number = -1;
  private singleTapTimer: number = -1;
  private padHoldDragTimer: number = -1;
  private padLongPressTimer: number = -1;
  private lastRailY: number = 0;
  private railHapticAccum: number = 0;
  private pendingMoveDx: number = 0;
  private pendingMoveDy: number = 0;
  private pendingScrollDy: number = 0;
  private leftBtnFingerId: number = -1;
  private padFingerId: number = -1;
  private padLastX: number = 0;
  private padLastY: number = 0;
  private padOriginX: number = 0;
  private padOriginY: number = 0;
  private padStartMs: number = 0;
  private padPanActive: boolean = false;
  private padTapCandidateValid: boolean = false;
  private padSecondTapPending: boolean = false;
  private padDragActive: boolean = false;
  private padLongPressFired: boolean = false;
  private railScrolling: boolean = false;
  private lastScrollLockState: boolean = false;
  private remoteStateListener: RemoteControlStateListener = (snapshot: RemoteControlStateSnapshot) => {
    if (snapshot.deviceId === this.pairedDeviceId) {
      this.remoteEnabled = snapshot.enabled;
      this.remoteReason = snapshot.reason;
      if (!snapshot.enabled) {
        this.resetAllInputStates(false);
      }
    }
  };

  aboutToAppear(): void {
    controlChannelManager().subscribeRemoteControlState(this.remoteStateListener);
    controlChannelManager().notifyRemotePresenceForegroundChanged(!isAbilityInBackground());
    controlChannelManager().setRemoteControlPagePresence(this.pairedDeviceId, true);
    this.refreshRemoteState();
  }

  aboutToDisappear(): void {
    controlChannelManager().setRemoteControlPagePresence(this.pairedDeviceId, false);
    controlChannelManager().unsubscribeRemoteControlState(this.remoteStateListener);
    this.resetAllInputStates(true);
  }

  onPairedDeviceChanged(): void {
    this.resetAllInputStates(false);
    controlChannelManager().setRemoteControlPagePresence(this.pairedDeviceId, true);
    this.refreshRemoteState();
  }

  onAvailabilityChanged(): void {
    if (!this.isTargetOnline) {
      this.resetAllInputStates(false);
    } else {
      controlChannelManager().setRemoteControlPagePresence(this.pairedDeviceId, true);
    }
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
    const scrollDy: number = Math.round(this.pendingScrollDy);
    this.pendingScrollDy = 0;
    if (scrollDy !== 0) {
      controlChannelManager().sendRemoteScroll(this.pairedDeviceId, scrollDy);
    }
    const dx: number = Math.round(this.pendingMoveDx);
    const dy: number = Math.round(this.pendingMoveDy);
    this.pendingMoveDx = 0;
    this.pendingMoveDy = 0;
    if (dx !== 0 || dy !== 0) {
      controlChannelManager().sendRemoteMove(this.pairedDeviceId, dx, dy);
    }
  }

  private syncScrollLock(): void {
    const locked: boolean = this.leftBtnFingerId >= 0 || this.leftButtonPressed ||
      this.padFingerId >= 0 || this.padDragActive || this.railScrolling;
    if (locked !== this.lastScrollLockState) {
      this.lastScrollLockState = locked;
      this.onScrollLockChange(locked);
    }
  }

  private clearSingleTapTimer(): void {
    if (this.singleTapTimer >= 0) {
      clearTimeout(this.singleTapTimer);
      this.singleTapTimer = -1;
    }
  }

  private clearPadHoldDragTimer(): void {
    if (this.padHoldDragTimer >= 0) {
      clearTimeout(this.padHoldDragTimer);
      this.padHoldDragTimer = -1;
    }
  }

  private clearPadLongPressTimer(): void {
    if (this.padLongPressTimer >= 0) {
      clearTimeout(this.padLongPressTimer);
      this.padLongPressTimer = -1;
    }
  }

  private triggerPadLongPressRightClick(): void {
    this.clearPadLongPressTimer();
    if (!this.canControl() || this.padFingerId < 0 || this.padPanActive ||
      this.padSecondTapPending || this.padDragActive || this.leftButtonPressed ||
      !this.padTapCandidateValid) {
      return;
    }
    this.padLongPressFired = true;
    this.padTapCandidateValid = false;
    playHaptic('pptStep');
    controlChannelManager().sendRemoteClick(this.pairedDeviceId, 'right');
  }

  private flushPendingSingleTapNow(): void {
    if (this.singleTapTimer < 0) {
      return;
    }
    this.clearSingleTapTimer();
    if (this.canControl() && this.leftBtnFingerId < 0 && !this.padDragActive) {
      playHaptic('tapSoft');
      controlChannelManager().sendRemoteClick(this.pairedDeviceId, 'left');
    }
  }

  private scheduleSingleTapEmission(): void {
    this.clearSingleTapTimer();
    const targetId: string = this.pairedDeviceId;
    this.singleTapTimer = setTimeout(() => {
      this.singleTapTimer = -1;
      if (this.canControl() && this.pairedDeviceId === targetId &&
        this.leftBtnFingerId < 0 && !this.padDragActive && !this.padSecondTapPending) {
        playHaptic('tapSoft');
        controlChannelManager().sendRemoteClick(targetId, 'left');
      }
    }, doubleTapGapMs);
  }

  /**
   * 统一收敛两端左键按住状态（底部「左键」按住 与 触控板双击第 2 下按住拖拽）：
   * 保证 left_down 与 left_up 永远严格成对下发，绝不重复按下或交叠提前松手。
   */
  private syncRemoteLeftHoldState(emitRemote: boolean): void {
    const shouldHold: boolean = this.leftBtnFingerId >= 0 || this.padDragActive;
    if (shouldHold !== this.leftButtonPressed) {
      this.leftButtonPressed = shouldHold;
      if (emitRemote && this.canControl()) {
        controlChannelManager().sendRemoteClick(this.pairedDeviceId, shouldHold ? 'left_down' : 'left_up');
      }
    }
    this.touchpadDragging = this.padDragActive;
    this.syncScrollLock();
  }

  private activatePadDragFromSecondTap(): void {
    this.clearPadHoldDragTimer();
    this.padSecondTapPending = false;
    this.padTapCandidateValid = false;
    if (!this.canControl() || this.padFingerId < 0) {
      return;
    }
    if (!this.padDragActive) {
      this.padDragActive = true;
      playHaptic('tapSoft');
      this.syncRemoteLeftHoldState(true);
    }
  }

  private releaseHeldLeftButton(emitRemoteUp: boolean = true): void {
    this.leftBtnFingerId = -1;
    this.syncRemoteLeftHoldState(emitRemoteUp);
  }

  private settlePadFinger(emitTapClickIfEligible: boolean): void {
    this.clearPadHoldDragTimer();
    this.clearPadLongPressTimer();
    const wasSecondTapPending: boolean = this.padSecondTapPending;
    const wasPadDragging: boolean = this.padDragActive;
    const wasLongPressFired: boolean = this.padLongPressFired;
    const withinDuration: boolean = (Date.now() - this.padStartMs) <= tapMaxDurationMs;
    const canQuickTap: boolean = emitTapClickIfEligible &&
      this.padTapCandidateValid &&
      !this.padPanActive &&
      !this.leftButtonPressed &&
      !wasPadDragging &&
      !wasLongPressFired &&
      withinDuration;

    this.padSecondTapPending = false;
    this.padDragActive = false;
    this.padLongPressFired = false;
    this.padFingerId = -1;
    this.padPanActive = false;
    this.padTapCandidateValid = false;
    this.touchpadActive = false;
    if (this.flushTimer >= 0) {
      clearTimeout(this.flushTimer);
      this.flushTimer = -1;
    }
    this.flushPending();
    if (wasPadDragging) {
      this.syncRemoteLeftHoldState(true);
    } else {
      this.touchpadDragging = false;
    }
    if (canQuickTap && this.canControl()) {
      if (wasSecondTapPending) {
        playHaptic('tapSoft');
        controlChannelManager().sendRemoteClick(this.pairedDeviceId, 'double_left');
      } else {
        this.scheduleSingleTapEmission();
      }
    }
    this.syncScrollLock();
  }

  private resetAllInputStates(emitRemoteUp: boolean): void {
    this.clearSingleTapTimer();
    this.clearPadHoldDragTimer();
    this.clearPadLongPressTimer();
    if (this.flushTimer >= 0) {
      clearTimeout(this.flushTimer);
      this.flushTimer = -1;
    }
    if (emitRemoteUp && this.canControl()) {
      this.flushPending();
    } else {
      this.pendingMoveDx = 0;
      this.pendingMoveDy = 0;
      this.pendingScrollDy = 0;
    }
    this.leftBtnFingerId = -1;
    this.padDragActive = false;
    this.padSecondTapPending = false;
    this.padLongPressFired = false;
    this.syncRemoteLeftHoldState(emitRemoteUp);
    this.padFingerId = -1;
    this.padPanActive = false;
    this.padTapCandidateValid = false;
    this.touchpadActive = false;
    this.touchpadDragging = false;
    this.activeScrollSide = '';
    this.railScrolling = false;
    this.railHapticAccum = 0;
    this.syncScrollLock();
  }

  private beginRailScroll(side: string): void {
    this.flushPendingSingleTapNow();
    this.lastRailY = 0;
    this.railHapticAccum = 0;
    if (!this.canControl()) {
      return;
    }
    this.activeScrollSide = side;
    this.railScrolling = true;
    this.syncScrollLock();
    playHaptic('tabTick');
  }

  private updateRailScroll(side: string, event: GestureEvent): void {
    if (!this.canControl()) {
      return;
    }
    const deltaY: number = event.offsetY - this.lastRailY;
    this.lastRailY = event.offsetY;
    const scrollDelta: number = deltaY * railScrollSensitivity;
    this.pendingScrollDy += scrollDelta;
    const phaseStep: number = deltaY / this.currentWheelStepVp();
    if (side === 'left') {
      this.leftWheelPhase = (((this.leftWheelPhase + phaseStep) % 1) + 1) % 1;
    } else {
      this.rightWheelPhase = (((this.rightWheelPhase + phaseStep) % 1) + 1) % 1;
    }
    this.railHapticAccum += Math.abs(scrollDelta);
    if (this.railHapticAccum >= railHapticStep) {
      this.railHapticAccum %= railHapticStep;
      playHaptic('tabTick');
    }
    this.scheduleFlush();
  }

  private endRailScroll(): void {
    this.activeScrollSide = '';
    this.railScrolling = false;
    this.railHapticAccum = 0;
    this.syncScrollLock();
    if (this.flushTimer >= 0) {
      clearTimeout(this.flushTimer);
      this.flushTimer = -1;
    }
    this.flushPending();
  }

  private wheelNormAngle(slot: number, phase: number): number {
    const u: number = (slot + phase) / wheelHalfSlots;
    if (u <= -1) {
      return -1;
    }
    if (u >= 1) {
      return 1;
    }
    return u;
  }

  private currentWheelRadiusVp(): number {
    return Math.max(minWheelRadiusVp, Math.round(this.touchpadSideVp * wheelRadiusRatio));
  }

  private currentWheelStepVp(): number {
    return this.currentWheelRadiusVp() * Math.PI / (wheelHalfSlots * 2);
  }

  private wheelOffsetY(slot: number, phase: number): number {
    // 圆柱正投影 y = R * sin(theta)：中间稀疏，越靠近上下两端自动压缩变密集
    const u: number = this.wheelNormAngle(slot, phase);
    return this.currentWheelRadiusVp() * Math.sin(u * Math.PI * 0.5);
  }

  private wheelBarWidth(slot: number, phase: number): number {
    const u: number = this.wheelNormAngle(slot, phase);
    return 11 + 7 * Math.cos(u * Math.PI * 0.5);
  }

  private wheelBarHeight(slot: number, phase: number): number {
    const u: number = this.wheelNormAngle(slot, phase);
    return 1.2 + 1.2 * Math.cos(u * Math.PI * 0.5);
  }

  private wheelBarOpacity(slot: number, phase: number, isActive: boolean): number {
    const u: number = this.wheelNormAngle(slot, phase);
    if (Math.abs(u) >= 1) {
      return 0;
    }
    const curve: number = Math.pow(Math.cos(u * Math.PI * 0.5), 1.15);
    return (isActive ? 0.94 : 0.62) * curve;
  }

  private isPointInComponent(pt: TouchObject, id: string): boolean {
    try {
      const uiCtx = this.getUIContext();
      const info: componentUtils.ComponentInfo = uiCtx.getComponentUtils().getRectangleById(id);
      if (info.size.width <= 0 || info.size.height <= 0) {
        return false;
      }
      const left: number = uiCtx.px2vp(info.windowOffset.x);
      const top: number = uiCtx.px2vp(info.windowOffset.y);
      const width: number = uiCtx.px2vp(info.size.width);
      const height: number = uiCtx.px2vp(info.size.height);
      return pt.windowX >= left && pt.windowX <= left + width &&
        pt.windowY >= top && pt.windowY <= top + height;
    } catch (_) {
      return false;
    }
  }

  private findTouchById(points: TouchObject[], fingerId: number): TouchObject | undefined {
    for (let i = 0; i < points.length; i++) {
      if (points[i].id === fingerId) {
        return points[i];
      }
    }
    return undefined;
  }

  private hasRemainingActiveTouch(touches: TouchObject[], endedPoints: TouchObject[]): boolean {
    for (let i = 0; i < touches.length; i++) {
      const t: TouchObject = touches[i];
      if (t.type === TouchType.Up || t.type === TouchType.Cancel) {
        continue;
      }
      let wasEnded: boolean = false;
      for (let j = 0; j < endedPoints.length; j++) {
        if (endedPoints[j].id === t.id) {
          wasEnded = true;
          break;
        }
      }
      if (!wasEnded) {
        return true;
      }
    }
    return false;
  }

  /**
   * 卡片级多指触摸协同路由器（完全复刻笔记本触摸板 + 独立左键）：
   * - 触控板单指轻点发 left，连按两下快速抬起发 double_left；
   * - 触控板双击第 2 下按住（移动 >= 4 vp 或按住满 180 ms）自动触发 left_down 进入单指拖拽，松手发送 left_up；
   * - 亦可按住底部「左键」胶囊（left_down）再用另一指反复滑移（move），无论哪指先按皆可协同。
   */
  private handleCardTouch(event: TouchEvent): void {
    if (!this.canControl()) {
      this.resetAllInputStates(false);
      return;
    }
    if (event.type === TouchType.Down) {
      const addedPoints: TouchObject[] = event.changedTouches.length > 0 ? event.changedTouches : event.touches;
      for (let i = 0; i < addedPoints.length; i++) {
        const pt: TouchObject = addedPoints[i];
        if (pt.id === this.leftBtnFingerId || pt.id === this.padFingerId) {
          continue;
        }
        if (this.leftBtnFingerId < 0 && this.isPointInComponent(pt, 'remote-mouse-left')) {
          this.flushPendingSingleTapNow();
          this.clearPadHoldDragTimer();
          this.clearPadLongPressTimer();
          this.padSecondTapPending = false;
          this.leftBtnFingerId = pt.id;
          this.padTapCandidateValid = false;
          if (!this.leftButtonPressed) {
            playHaptic('tapSoft');
          }
          this.syncRemoteLeftHoldState(true);
        } else if (this.padFingerId < 0 && this.isPointInComponent(pt, 'remote-touchpad-main')) {
          const isSecondTapContinuation: boolean = this.singleTapTimer >= 0 &&
            this.leftBtnFingerId < 0 &&
            !this.padDragActive;
          this.clearSingleTapTimer();
          this.padFingerId = pt.id;
          this.padLastX = pt.windowX;
          this.padLastY = pt.windowY;
          this.padOriginX = pt.windowX;
          this.padOriginY = pt.windowY;
          this.padStartMs = Date.now();
          this.padPanActive = false;
          this.padLongPressFired = false;
          this.touchpadActive = true;
          this.clearPadLongPressTimer();
          if (isSecondTapContinuation) {
            this.padSecondTapPending = true;
            this.padTapCandidateValid = true;
            this.clearPadHoldDragTimer();
            const capturedFingerId: number = pt.id;
            this.padHoldDragTimer = setTimeout(() => {
              this.padHoldDragTimer = -1;
              if (this.padSecondTapPending && this.padFingerId === capturedFingerId) {
                this.activatePadDragFromSecondTap();
              }
            }, tapHoldDragActivateMs);
          } else {
            this.padSecondTapPending = false;
            this.padTapCandidateValid = !this.leftButtonPressed && !this.padDragActive;
            if (this.padTapCandidateValid && this.canControl()) {
              const capturedFingerId: number = pt.id;
              this.padLongPressTimer = setTimeout(() => {
                this.padLongPressTimer = -1;
                if (this.padFingerId === capturedFingerId) {
                  this.triggerPadLongPressRightClick();
                }
              }, longPressRightClickMs);
            }
          }
        }
      }
      this.syncScrollLock();
      return;
    }
    if (event.type === TouchType.Move) {
      if (this.padFingerId < 0) {
        return;
      }
      let padPt: TouchObject | undefined = this.findTouchById(event.touches, this.padFingerId);
      if (padPt === undefined) {
        padPt = this.findTouchById(event.changedTouches, this.padFingerId);
      }
      if (padPt === undefined) {
        return;
      }
      const totalDx: number = padPt.windowX - this.padOriginX;
      const totalDy: number = padPt.windowY - this.padOriginY;
      const totalDistSq: number = totalDx * totalDx + totalDy * totalDy;
      if (this.padLongPressFired) {
        return;
      }
      if (totalDistSq > tapMaxTravelSqVp) {
        this.padTapCandidateValid = false;
        this.clearPadLongPressTimer();
      }
      if (!this.padPanActive) {
        if (totalDistSq >= trackpadPanDistanceVp * trackpadPanDistanceVp) {
          this.clearPadLongPressTimer();
          if (this.padSecondTapPending) {
            this.activatePadDragFromSecondTap();
          }
          this.padPanActive = true;
          this.padTapCandidateValid = false;
          this.pendingMoveDx += totalDx * moveSensitivity;
          this.pendingMoveDy += totalDy * moveSensitivity;
          this.padLastX = padPt.windowX;
          this.padLastY = padPt.windowY;
          this.scheduleFlush();
        }
        return;
      }
      const deltaX: number = padPt.windowX - this.padLastX;
      const deltaY: number = padPt.windowY - this.padLastY;
      this.padLastX = padPt.windowX;
      this.padLastY = padPt.windowY;
      this.pendingMoveDx += deltaX * moveSensitivity;
      this.pendingMoveDy += deltaY * moveSensitivity;
      this.scheduleFlush();
      return;
    }
    if (event.type === TouchType.Up) {
      const releasedPoints: TouchObject[] = event.changedTouches;
      for (let i = 0; i < releasedPoints.length; i++) {
        const pt: TouchObject = releasedPoints[i];
        if (pt.id === this.leftBtnFingerId) {
          this.releaseHeldLeftButton(true);
        } else if (pt.id === this.padFingerId) {
          this.settlePadFinger(true);
        }
      }
      if (!this.hasRemainingActiveTouch(event.touches, releasedPoints)) {
        if (this.leftBtnFingerId >= 0 || this.leftButtonPressed) {
          this.releaseHeldLeftButton(true);
        }
        if (this.padFingerId >= 0) {
          this.settlePadFinger(releasedPoints.length === 0);
        }
        this.syncScrollLock();
      }
      return;
    }
    if (event.type === TouchType.Cancel) {
      const cancelledPoints: TouchObject[] = event.changedTouches;
      if (cancelledPoints.length === 0 || !this.hasRemainingActiveTouch(event.touches, cancelledPoints)) {
        this.resetAllInputStates(true);
        return;
      }
      for (let i = 0; i < cancelledPoints.length; i++) {
        const pt: TouchObject = cancelledPoints[i];
        if (pt.id === this.leftBtnFingerId) {
          this.releaseHeldLeftButton(true);
        } else if (pt.id === this.padFingerId) {
          this.settlePadFinger(false);
        }
      }
    }
  }

  private sendClick(button: RemoteMouseButton): void {
    if (!this.canControl()) {
      return;
    }
    this.flushPendingSingleTapNow();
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
  private scrollRail(side: string) {
    Stack({ alignContent: Alignment.Center }) {
      ForEach(wheelSlots, (slot: number) => {
        Column()
          .width(this.wheelBarWidth(slot, side === 'left' ? this.leftWheelPhase : this.rightWheelPhase))
          .height(this.wheelBarHeight(slot, side === 'left' ? this.leftWheelPhase : this.rightWheelPhase))
          .borderRadius(1.2)
          .backgroundColor($r('app.color.text_secondary'))
          .opacity(
            this.wheelBarOpacity(
              slot,
              side === 'left' ? this.leftWheelPhase : this.rightWheelPhase,
              this.activeScrollSide === side
            )
          )
          .translate({ y: this.wheelOffsetY(slot, side === 'left' ? this.leftWheelPhase : this.rightWheelPhase) })
      }, (slot: number) => `${side}-${slot}`)
    }
    .id(`remote-scroll-rail-${side}`)
    .width(34)
    .height(this.touchpadSideVp)
    .clip(true)
    .borderRadius(17)
    .backgroundColor($r('app.color.card_subtle_bg'))
    .border({
      width: this.activeScrollSide === side ? 1.2 : 0.8,
      color: this.activeScrollSide === side ? $r('app.color.brand_primary') : $r('app.color.card_border')
    })
    .backgroundBlurStyle(BlurStyle.COMPONENT_THIN)
    .opacity(this.canControl() ? 1.0 : 0.5)
    .onGestureJudgeBegin((_gestureInfo: GestureInfo, _event: BaseGestureEvent) => {
      return this.canControl() ? GestureJudgeResult.CONTINUE : GestureJudgeResult.REJECT;
    })
    .gesture(
      PanGesture({ fingers: 1, direction: PanDirection.Vertical, distance: 2 })
        .onActionStart(() => this.beginRailScroll(side))
        .onActionUpdate((event: GestureEvent) => this.updateRailScroll(side, event))
        .onActionEnd(() => this.endRailScroll())
        .onActionCancel(() => this.endRailScroll())
    )
  }

  @Builder
  private touchpadArea() {
    Row({ space: 8 }) {
      this.scrollRail('left')

      Stack({ alignContent: Alignment.Center }) {
        Column({ space: 6 }) {
          Text('单指滑动移动光标 · 轻点左键 · 长按右键')
            .fontSize(13)
            .fontWeight(FontWeight.Medium)
            .fontColor($r('app.color.text_secondary'))
          Text('双击左键 / 按住拖动 · 两侧竖条翻页')
            .fontSize(11)
            .fontColor($r('app.color.text_muted'))
        }
        .alignItems(HorizontalAlign.Center)
        .opacity(this.touchpadDragging ? 0 : (this.canControl() ? 0.5 : 0.9))

        if (this.touchpadActive && !this.touchpadDragging) {
          Circle()
            .width(52)
            .height(52)
            .fill($r('app.color.brand_soft_bg'))
            .opacity(0.5)
        }
        if (this.touchpadDragging) {
          Column({ space: 4 }) {
            Text('按住拖拽中')
              .fontSize(13)
              .fontWeight(FontWeight.Bold)
              .fontColor($r('app.color.brand_primary'))
            Text('松手自动释放左键')
              .fontSize(11)
              .fontColor($r('app.color.text_secondary'))
          }
          .alignItems(HorizontalAlign.Center)
          .padding({ left: 16, right: 16, top: 10, bottom: 10 })
          .borderRadius(16)
          .backgroundColor($r('app.color.brand_soft_bg'))
          .border({ width: 0.8, color: $r('app.color.brand_primary') })
        }
      }
      .id('remote-touchpad-main')
      .layoutWeight(1)
      .aspectRatio(1)
      .onAreaChange((_oldArea: Area, newArea: Area) => {
        const measured: number = typeof newArea.width === 'number'
          ? newArea.width
          : Number.parseFloat(String(newArea.width));
        if (measured > 0 && Math.abs(measured - this.touchpadSideVp) > 0.5) {
          this.touchpadSideVp = measured;
        }
      })
      .borderRadius(22)
      .backgroundColor($r('app.color.card_subtle_bg'))
      .border({
        width: this.touchpadDragging ? 1.2 : 0.8,
        color: this.touchpadDragging ? $r('app.color.brand_primary') : $r('app.color.card_border')
      })
      .backgroundBlurStyle(BlurStyle.COMPONENT_THIN)
      .opacity(this.canControl() ? 1.0 : 0.5)
      .onGestureJudgeBegin((_gestureInfo: GestureInfo, _event: BaseGestureEvent) => {
        return this.canControl() ? GestureJudgeResult.CONTINUE : GestureJudgeResult.REJECT;
      })
      .gesture(
        PanGesture({ fingers: 1, direction: PanDirection.All, distance: 1 })
          .onActionStart(() => {})
      )

      this.scrollRail('right')
    }
    .width('100%')
    .alignItems(VerticalAlign.Center)
  }

  @Builder
  private mouseButtons() {
    Row({ space: 10 }) {
      // 使用自定义视觉胶囊替代 Button，避免 ArkUI 按钮独占首指触摸链而阻止第二指滑动触控板
      Stack({ alignContent: Alignment.Center }) {
        Text(this.leftButtonPressed ? '左键 · 按住' : '左键')
          .fontSize(14)
          .fontWeight(FontWeight.Medium)
          .fontColor(
            !this.canControl()
              ? $r('app.color.btn_disabled_text')
              : (this.leftButtonPressed ? '#FFFFFF' : $r('app.color.btn_secondary_text'))
          )
      }
      .id('remote-mouse-left')
      .layoutWeight(1)
      .height(40)
      .borderRadius(20)
      .backgroundColor(
        !this.canControl()
          ? $r('app.color.btn_disabled_bg')
          : (this.leftButtonPressed ? $r('app.color.brand_primary') : $r('app.color.btn_secondary_bg'))
      )
      .scale(this.leftButtonPressed ? { x: 0.96, y: 0.96 } : { x: 1.0, y: 1.0 })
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
        Text('相对移动 / 按住拖拽 / 滚动')
          .fontSize(11)
          .fontColor($r('app.color.text_muted'))
      }
      .width('100%')
      .alignItems(VerticalAlign.Bottom)

      this.touchpadArea()
      this.mouseButtons()
    }
    .id('remote-touchpad-card')
    .width('100%')
    .padding(18)
    .backgroundColor($r('app.color.card_bg'))
    .borderRadius(22)
    .border({ width: 0.8, color: $r('app.color.card_border') })
    .shadow({ radius: 14, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 4 })
    .alignItems(HorizontalAlign.Start)
    .onTouch((event: TouchEvent) => this.handleCardTouch(event))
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
