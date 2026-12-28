/**
 * @file 应用入口 Ability：管理 UIAbility 生命周期。
 * 冷热启动（onCreate / onNewWant）时拦截启动 Want 中的系统分享内容；
 * 前后台切换时联动配对资产目录、后台传输标记与发现服务的挂起/恢复。
 */
import { AbilityConstant, UIAbility, Want } from '@kit.AbilityKit';
import { display, window } from '@kit.ArkUI';
import { hilog } from '@kit.PerformanceAnalysisKit';
import { setPairingFilesDir } from '../pairing/PairingAsset';
import {
  applyAppThemeMode,
  loadAppThemeMode,
  loadBackgroundKeepAliveEnabled,
  loadHapticsEnabled
} from '../discovery/DeviceSettingsStore';
import { setAbilityInBackground } from '../services/BackgroundTransferService';
import { controlChannelManager } from '../discovery/ControlChannelManager';
import { stopDiscoveryResponder, suspendControlForBackground } from '../services/DiscoveryUiBridge';
import {
  captureIncomingShareWant,
  captureQuickActionWant,
  notifyAbilityForeground,
  notifyWindowFocusActive
} from '../services/SystemShareBridge';

export default class EntryAbility extends UIAbility {
  private mainWindowStage: window.WindowStage | undefined = undefined;
  private mainWindow: window.Window | undefined = undefined;
  private readonly avoidAreaChangeCallback: (data: window.AvoidAreaOptions) => void =
    (data: window.AvoidAreaOptions) => {
      if (data.type === window.AvoidAreaType.TYPE_SYSTEM ||
        data.type === window.AvoidAreaType.TYPE_NAVIGATION_INDICATOR) {
        this.syncSafeInsets();
      }
    };
  private readonly windowStageEventCallback: (stageEvent: window.WindowStageEventType) => void =
    (stageEvent: window.WindowStageEventType) => {
      if (stageEvent === window.WindowStageEventType.ACTIVE) {
        setAbilityInBackground(false);
        notifyWindowFocusActive();
      }
    };
  /** 冷启动：初始化配对资产目录、清除后台标记，并拦截启动 Want 中的系统分享内容。 */
  onCreate(want: Want, _launchParam: AbilityConstant.LaunchParam): void {
    setPairingFilesDir(this.context.filesDir);
    setAbilityInBackground(false);
    loadAppThemeMode(this.context).then((mode) => {
      applyAppThemeMode(this.context, mode);
    }).catch(() => {});
    loadBackgroundKeepAliveEnabled(this.context).catch(() => {});
    loadHapticsEnabled(this.context).catch(() => {});
    captureQuickActionWant(want);
    captureIncomingShareWant(want).catch(() => {});
  }

  /** 热启动：Ability 已在运行时接收新 Want，处理方式与冷启动一致。 */
  onNewWant(want: Want, _launchParam: AbilityConstant.LaunchParam): void {
    setPairingFilesDir(this.context.filesDir);
    setAbilityInBackground(false);
    captureQuickActionWant(want);
    captureIncomingShareWant(want).catch(() => {});
  }

  /** 回到前台：清除后台标记并通知分享桥接层恢复。 */
  onForeground(): void {
    setAbilityInBackground(false);
    controlChannelManager().notifyRemotePresenceForegroundChanged(true);
    notifyAbilityForeground();
  }

  /** 退到后台：标记后台状态、上报离开操控前台、停止发现应答并挂起控制通道，与传输保活服务联动。 */
  onBackground(): void {
    setAbilityInBackground(true);
    controlChannelManager().notifyRemotePresenceForegroundChanged(false);
    stopDiscoveryResponder();
    suspendControlForBackground();
  }

  /** 读取状态栏与底部导航条高度（vp）写入 AppStorage，支撑全屏连续渐变布局。 */
  private syncSafeInsets(): void {
    const win = this.mainWindow;
    if (win === undefined) {
      return;
    }
    try {
      const density = display.getDefaultDisplaySync().densityPixels || 1;
      const sysArea = win.getWindowAvoidArea(window.AvoidAreaType.TYPE_SYSTEM);
      const navArea = win.getWindowAvoidArea(window.AvoidAreaType.TYPE_NAVIGATION_INDICATOR);
      const topVp = Math.max(0, sysArea.topRect.height / density);
      const bottomVp = Math.max(0, navArea.bottomRect.height / density);
      AppStorage.setOrCreate<number>('topSafeInsetVp', topVp);
      AppStorage.setOrCreate<number>('bottomSafeInsetVp', bottomVp);
    } catch (error) {
      hilog.warn(0x0000, 'HongChuangLink', 'Failed to read avoid area: %{public}s', String(error));
    }
  }

  /** 创建主窗口并加载首页。 */
  onWindowStageCreate(windowStage: window.WindowStage): void {
    this.mainWindowStage = windowStage;
    try {
      windowStage.on('windowStageEvent', this.windowStageEventCallback);
    } catch (error) {
      hilog.warn(0x0000, 'HongChuangLink', 'Failed to subscribe windowStageEvent: %{public}s', String(error));
    }
    try {
      const mainWindow = windowStage.getMainWindowSync();
      this.mainWindow = mainWindow;
      mainWindow.setWindowLayoutFullScreen(true).catch((error: Error) => {
        hilog.warn(0x0000, 'HongChuangLink', 'Failed to enable fullscreen layout: %{public}s', String(error));
      });
      this.syncSafeInsets();
      mainWindow.on('avoidAreaChange', this.avoidAreaChangeCallback);
    } catch (error) {
      hilog.warn(0x0000, 'HongChuangLink', 'Failed to configure main window insets: %{public}s', String(error));
    }
    windowStage.loadContent('pages/Index', (error) => {
      if (error.code) {
        hilog.error(0x0000, 'HongChuangLink', 'Failed to load the home page: %{public}d', error.code);
      }
      this.syncSafeInsets();
    });
  }

  /** 销毁主窗口时注销事件监听，避免回调泄漏。 */
  onWindowStageDestroy(): void {
    const win = this.mainWindow;
    this.mainWindow = undefined;
    if (win !== undefined) {
      try {
        win.off('avoidAreaChange', this.avoidAreaChangeCallback);
      } catch (error) {
        hilog.warn(0x0000, 'HongChuangLink', 'Failed to unsubscribe avoidAreaChange: %{public}s', String(error));
      }
    }
    const stage = this.mainWindowStage;
    this.mainWindowStage = undefined;
    if (stage !== undefined) {
      try {
        stage.off('windowStageEvent', this.windowStageEventCallback);
      } catch (error) {
        hilog.warn(0x0000, 'HongChuangLink', 'Failed to unsubscribe windowStageEvent: %{public}s', String(error));
      }
    }
  }
}
