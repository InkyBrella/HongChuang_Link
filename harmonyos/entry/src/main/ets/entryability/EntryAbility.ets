/**
 * @file 应用入口 Ability：管理 UIAbility 生命周期。
 * 冷热启动（onCreate / onNewWant）时拦截启动 Want 中的系统分享内容；
 * 前后台切换时联动配对资产目录、后台传输标记与发现服务的挂起/恢复。
 */
import { AbilityConstant, UIAbility, Want } from '@kit.AbilityKit';
import { window } from '@kit.ArkUI';
import { hilog } from '@kit.PerformanceAnalysisKit';
import { setPairingFilesDir } from '../pairing/PairingAsset';
import { applyAppThemeMode, loadAppThemeMode } from '../discovery/DeviceSettingsStore';
import { setAbilityInBackground } from '../services/BackgroundTransferService';
import { stopDiscoveryResponder, suspendControlForBackground } from '../services/DiscoveryUiBridge';
import { captureIncomingShareWant, notifyAbilityForeground, notifyWindowFocusActive } from '../services/SystemShareBridge';

export default class EntryAbility extends UIAbility {
  private mainWindowStage: window.WindowStage | undefined = undefined;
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
    captureIncomingShareWant(want).catch(() => {});
  }

  /** 热启动：Ability 已在运行时接收新 Want，处理方式与冷启动一致。 */
  onNewWant(want: Want, _launchParam: AbilityConstant.LaunchParam): void {
    setPairingFilesDir(this.context.filesDir);
    setAbilityInBackground(false);
    captureIncomingShareWant(want).catch(() => {});
  }

  /** 回到前台：清除后台标记并通知分享桥接层恢复。 */
  onForeground(): void {
    setAbilityInBackground(false);
    notifyAbilityForeground();
  }

  /** 退到后台：标记后台状态、停止发现应答并挂起控制通道，与传输保活服务联动。 */
  onBackground(): void {
    setAbilityInBackground(true);
    stopDiscoveryResponder();
    suspendControlForBackground();
  }

  /** 创建主窗口并加载首页。 */
  onWindowStageCreate(windowStage: window.WindowStage): void {
    this.mainWindowStage = windowStage;
    try {
      windowStage.on('windowStageEvent', this.windowStageEventCallback);
    } catch (error) {
      hilog.warn(0x0000, 'HongChuangLink', 'Failed to subscribe windowStageEvent: %{public}s', String(error));
    }
    windowStage.loadContent('pages/Index', (error) => {
      if (error.code) {
        hilog.error(0x0000, 'HongChuangLink', 'Failed to load the home page: %{public}d', error.code);
      }
    });
  }

  /** 销毁主窗口时注销事件监听，避免回调泄漏。 */
  onWindowStageDestroy(): void {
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
