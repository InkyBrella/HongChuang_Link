/**
 * @file 后台长时任务协调服务。
 * 维护应用前后台状态标记，并统一协调文件传输（dataTransfer）与
 * 屏幕共享（audioRecording）两类长时任务的生命周期与节流进度通知，
 * 防止应用退后台后被系统冻结。
 */
import { common, wantAgent, WantAgent } from '@kit.AbilityKit';
import { backgroundTaskManager } from '@kit.BackgroundTasksKit';
import { notificationManager } from '@kit.NotificationKit';
import { hilog } from '@kit.PerformanceAnalysisKit';

/** 传输保活使用的固定通知 ID。 */
const transferNotificationId: number = 2026;

/** 日志输出域。 */
const logDomain: number = 0x0226;

/** 日志标签。 */
const logTag: string = 'HclBgTransfer';

/** 应用是否处于后台。 */
let appInBackground: boolean = false;

/** 当前正在进行的传输任务数量。 */
let activeTransferTasks: number = 0;

/** 当前正在进行的屏幕共享任务数量。 */
let activeScreenTasks: number = 0;

/** 是否已开启空闲态多设备后台保活（multiDeviceConnection）。 */
let multiDeviceKeepAliveActive: boolean = false;

/** 长时任务是否已启动。 */
let bgRunningStarted: boolean = false;

/** 当前长时任务生效的模式列表序列化键。 */
let activeBgModesKey: string = '';

/** 当前长时任务通知使用的通知 ID。 */
let activeNotificationId: number = transferNotificationId;

/** 长时任务取消监听是否已注册。 */
let cancelListenerRegistered: boolean = false;

/** 是否已尝试过一次通知授权请求（无论成败仅尝试一次）。 */
let notificationPermissionPrompted: boolean = false;

/** 上一次进度通知发布时间（毫秒时间戳）。 */
let lastProgressNotifyMs: number = 0;

/** 实况窗发布失败降级日志仅输出一次，避免高频刷屏。 */
let liveViewFallbackLogged: boolean = false;

export type ContinuousTaskCancelHandler = () => void;

const cancelHandlers: ContinuousTaskCancelHandler[] = [];

export function registerContinuousTaskCancelHandler(handler: ContinuousTaskCancelHandler): void {
  if (cancelHandlers.indexOf(handler) < 0) {
    cancelHandlers.push(handler);
  }
}

export function unregisterContinuousTaskCancelHandler(handler: ContinuousTaskCancelHandler): void {
  const index = cancelHandlers.indexOf(handler);
  if (index >= 0) {
    cancelHandlers.splice(index, 1);
  }
}

function parsePercentFromDetail(detail: string): number {
  const match = detail.match(/(\d{1,3})\s*%/);
  if (match !== null && match.length >= 2) {
    const parsed = Number(match[1]);
    if (Number.isFinite(parsed)) {
      return Math.min(100, Math.max(0, Math.floor(parsed)));
    }
  }
  return 0;
}

function extractFileNameFromDetail(detail: string): string {
  const sepIndex = detail.indexOf(' · ');
  if (sepIndex > 0) {
    return detail.substring(0, sepIndex);
  }
  return detail;
}

/**
 * 更新应用前后台状态标记。
 *
 * @param inBackground 是否处于后台
 */
export function setAbilityInBackground(inBackground: boolean): void {
  appInBackground = inBackground;
}

/**
 * 查询应用是否处于后台。
 *
 * @returns 后台标记
 */
export function isAbilityInBackground(): boolean {
  return appInBackground;
}

/**
 * 按当前任务计数同步长时任务状态：
 * 无任务时停止长时任务；未启动时按模式数组启动；
 * 已启动但模式组合变化时更新模式列表。
 *
 * @param context 应用上下文
 */
async function syncBackgroundRunning(context: common.Context, allowStart: boolean = true): Promise<void> {
  if (!cancelListenerRegistered) {
    cancelListenerRegistered = true;
    try {
      backgroundTaskManager.on('continuousTaskCancel',
        (info: backgroundTaskManager.ContinuousTaskCancelInfo): void => {
          bgRunningStarted = false;
          activeBgModesKey = '';
          activeNotificationId = transferNotificationId;
          multiDeviceKeepAliveActive = false;
          hilog.warn(logDomain, logTag, '系统触发长时任务取消回调 reason=%{public}d id=%{public}d',
            typeof info.reason === 'number' ? info.reason : -1,
            typeof info.id === 'number' ? info.id : -1);
          const snapshot: ContinuousTaskCancelHandler[] = cancelHandlers.slice();
          for (let index = 0; index < snapshot.length; index++) {
            try {
              snapshot[index]();
            } catch (_) {
            }
          }
        });
    } catch (_) {
      // 监听注册失败不影响长时任务的正常申请与释放。
    }
  }
  const modes: string[] = [];
  if (activeTransferTasks > 0) {
    modes.push('dataTransfer');
  }
  if (activeScreenTasks > 0) {
    modes.push('audioRecording');
  }
  if (multiDeviceKeepAliveActive) {
    modes.push('multiDeviceConnection');
  }
  if (modes.length === 0) {
    if (bgRunningStarted) {
      bgRunningStarted = false;
      activeBgModesKey = '';
      activeNotificationId = transferNotificationId;
      try {
        await backgroundTaskManager.stopBackgroundRunning(context);
      } catch (_) {
      }
    }
    return;
  }
  if (!bgRunningStarted) {
    if (!allowStart) {
      return;
    }
    let agent: WantAgent | undefined = undefined;
    try {
      const abilityCtx: common.UIAbilityContext = context as common.UIAbilityContext;
      const resolvedBundleName: string =
        abilityCtx.abilityInfo !== undefined && abilityCtx.abilityInfo.bundleName.length > 0
          ? abilityCtx.abilityInfo.bundleName
          : context.applicationInfo.name;
      const resolvedAbilityName: string =
        abilityCtx.abilityInfo !== undefined && abilityCtx.abilityInfo.name.length > 0
          ? abilityCtx.abilityInfo.name
          : 'EntryAbility';
      const info: wantAgent.WantAgentInfo = {
        wants: [{ bundleName: resolvedBundleName, abilityName: resolvedAbilityName }],
        actionType: wantAgent.OperationType.START_ABILITY,
        requestCode: 0,
        actionFlags: [wantAgent.WantAgentFlags.UPDATE_PRESENT_FLAG]
      };
      agent = await wantAgent.getWantAgent(info);
    } catch (_) {
      agent = undefined;
    }
    if (agent !== undefined) {
      try {
        const notify = await backgroundTaskManager.startBackgroundRunning(context, modes, agent);
        bgRunningStarted = true;
        activeBgModesKey = modes.join(',');
        if (notify !== undefined && typeof notify.notificationId === 'number' && notify.notificationId > 0) {
          activeNotificationId = notify.notificationId;
        }
      } catch (error) {
        const message = error instanceof Error ? error.message : '未知错误';
        hilog.warn(logDomain, logTag, '按模式数组启动长时任务失败，回退单模式: %{public}s', message);
        try {
          await backgroundTaskManager.startBackgroundRunning(context,
            activeScreenTasks > 0 ? backgroundTaskManager.BackgroundMode.AUDIO_RECORDING :
              (activeTransferTasks > 0 ? backgroundTaskManager.BackgroundMode.DATA_TRANSFER :
                backgroundTaskManager.BackgroundMode.MULTI_DEVICE_CONNECTION), agent);
          bgRunningStarted = true;
          activeBgModesKey = modes.join(',');
        } catch (fallbackError) {
          const fallbackMessage = fallbackError instanceof Error ? fallbackError.message : '未知错误';
          hilog.warn(logDomain, logTag, '启动长时任务失败: %{public}s', fallbackMessage);
        }
      }
    }
    return;
  }
  if (modes.join(',') !== activeBgModesKey) {
    try {
      const notify = await backgroundTaskManager.updateBackgroundRunning(context, modes);
      activeBgModesKey = modes.join(',');
      if (notify !== undefined && typeof notify.notificationId === 'number' && notify.notificationId > 0) {
        activeNotificationId = notify.notificationId;
      }
    } catch (error) {
      const message = error instanceof Error ? error.message : '未知错误';
      hilog.warn(logDomain, logTag, '更新长时任务模式失败: %{public}s', message);
    }
  }
}

/**
 * 开始一次传输保活周期：登记传输任务计数，按需请求通知授权、
 * 同步长时任务状态，并立即发布一条初始进度通知。
 *
 * @param context 应用上下文
 * @param title 通知标题
 * @param detail 通知正文
 */
export async function beginTransferKeepAlive(context: common.Context, title: string,
  detail: string): Promise<void> {
  activeTransferTasks += 1;
  if (!notificationPermissionPrompted) {
    notificationPermissionPrompted = true;
    try {
      await notificationManager.requestEnableNotification(context as common.UIAbilityContext);
    } catch (_) {
    }
  }
  await syncBackgroundRunning(context);
  await updateTransferKeepAliveProgress(title, detail, true, 0, detail);
}

/**
 * 发布（或节流更新）传输保活进度通知：
 * 优先按鸿蒙 dataTransfer 长时任务规范发布系统实况窗（NOTIFICATION_CONTENT_SYSTEM_LIVE_VIEW + typeCode=8 +
 * SlotType.LIVE_VIEW + downloadTemplate），若目标系统/渠道不支持则自动平滑回退至普通文本通知。
 * 非 force 调用将按 800 毫秒间隔节流。
 *
 * @param title 通知标题
 * @param detail 通知正文
 * @param force 是否跳过节流强制发布
 * @param progressPercent 可选显式百分比（0..100）
 * @param fileName 可选文件名（用于实况窗 downloadTemplate）
 */
export async function updateTransferKeepAliveProgress(title: string, detail: string,
  force: boolean = false, progressPercent?: number, fileName?: string): Promise<void> {
  if (activeTransferTasks <= 0) {
    return;
  }
  const now = Date.now();
  if (!force && now - lastProgressNotifyMs < 800) {
    return;
  }
  lastProgressNotifyMs = now;
  const pct: number = progressPercent !== undefined && Number.isFinite(progressPercent)
    ? Math.min(100, Math.max(0, Math.floor(progressPercent)))
    : parsePercentFromDetail(detail);
  const resolvedFileName: string = fileName !== undefined && fileName.length > 0
    ? fileName
    : extractFileNameFromDetail(detail);
  const templateData: Record<string, Object> = {
    'title': title,
    'fileName': resolvedFileName,
    'progressValue': pct,
    'progressMaxValue': 100
  };
  const downloadTemplate: notificationManager.NotificationTemplate = {
    name: 'downloadTemplate',
    data: templateData
  };
  const liveViewRequest: notificationManager.NotificationRequest = {
    id: activeNotificationId,
    notificationSlotType: notificationManager.SlotType.LIVE_VIEW,
    content: {
      notificationContentType: notificationManager.ContentType.NOTIFICATION_CONTENT_SYSTEM_LIVE_VIEW,
      systemLiveView: {
        typeCode: 8,
        title: title,
        text: detail
      }
    },
    template: downloadTemplate
  };
  try {
    await notificationManager.publish(liveViewRequest);
    return;
  } catch (error) {
    if (!liveViewFallbackLogged) {
      liveViewFallbackLogged = true;
      const msg = error instanceof Error ? error.message : String(error);
      hilog.warn(logDomain, logTag, '实况窗进度通知发布失败，回退普通文本通知: %{public}s', msg);
    }
  }
  const fallbackRequest: notificationManager.NotificationRequest = {
    id: activeNotificationId,
    content: {
      notificationContentType: notificationManager.ContentType.NOTIFICATION_CONTENT_BASIC_TEXT,
      normal: {
        title: title,
        text: detail
      }
    }
  };
  try {
    await notificationManager.publish(fallbackRequest);
  } catch (_) {
  }
}

/**
 * 结束一次传输保活周期：递减任务计数，最后一个任务结束时
 * 同步停止长时任务并按需撤销保活通知。
 *
 * @param context 应用上下文
 */
export async function endTransferKeepAlive(context: common.Context): Promise<void> {
  if (activeTransferTasks > 0) {
    activeTransferTasks -= 1;
  }
  if (activeTransferTasks === 0) {
    const prevNotifyId = activeNotificationId;
    await syncBackgroundRunning(context, false);
    if (prevNotifyId === transferNotificationId) {
      try {
        await notificationManager.cancel(transferNotificationId);
      } catch (_) {
      }
    }
  }
}

/**
 * 开始一次屏幕共享保活周期：登记屏幕任务计数并同步长时任务状态。
 *
 * @param context 应用上下文
 */
export async function beginScreenKeepAlive(context: common.Context): Promise<void> {
  activeScreenTasks += 1;
  await syncBackgroundRunning(context, true);
}

/**
 * 结束一次屏幕共享保活周期：递减屏幕任务计数并同步长时任务状态。
 *
 * @param context 应用上下文
 */
export async function endScreenKeepAlive(context: common.Context): Promise<void> {
  if (activeScreenTasks > 0) {
    activeScreenTasks -= 1;
  }
  await syncBackgroundRunning(context, false);
}

/**
 * 查询多设备后台保活（multiDeviceConnection）长时任务当前是否实际生效。
 */
export function isMultiDeviceKeepAliveRunning(): boolean {
  return multiDeviceKeepAliveActive && bgRunningStarted &&
    activeBgModesKey.indexOf('multiDeviceConnection') >= 0;
}

/**
 * 启停多设备互联后台保活（multiDeviceConnection）：
 * 仅在用户显式开启开关且存在在线电脑连接时启动（系统将显示可感知的常驻通知），
 * 关闭开关、断开连接或撤销授权时立即释放。
 */
export async function setMultiDeviceKeepAlive(context: common.Context, active: boolean): Promise<void> {
  if (!active) {
    if (!multiDeviceKeepAliveActive) {
      return;
    }
    multiDeviceKeepAliveActive = false;
    await syncBackgroundRunning(context, false);
    return;
  }
  if (isMultiDeviceKeepAliveRunning()) {
    return;
  }
  multiDeviceKeepAliveActive = true;
  if (!notificationPermissionPrompted) {
    notificationPermissionPrompted = true;
    try {
      await notificationManager.requestEnableNotification(context as common.UIAbilityContext);
    } catch (_) {
    }
  }
  await syncBackgroundRunning(context, !appInBackground);
}

/** 后台收到电脑文件分享的独立通知 ID（不与长时任务通知 2026 冲突）。 */
const incomingFileBannerId: number = 2101;

/** 后台收到电脑文本/链接的独立通知 ID（不与长时任务通知 2026 冲突）。 */
const incomingMessageBannerId: number = 2102;

/** 后台收到电脑撤销授权/删除配对的独立通知 ID。 */
const revokedBannerId: number = 2103;

/** 已尝试注册过的横幅通知槽位集合。 */
const registeredBannerSlots: Set<number> = new Set<number>();

/**
 * 后台常驻期间收到电脑文本或文件时发布系统顶部横幅通知（LEVEL_HIGH 槽位），
 * 点击通知直接携带 hcl_quick_action 拉起对应功能页。
 */
export async function publishIncomingArrivalBanner(
  context: common.Context,
  kind: 'file' | 'message' | 'revoked',
  title: string,
  text: string,
  quickAction: 'ReceiveShare' | 'SendConfirm' | 'Home'
): Promise<void> {
  const slotType: notificationManager.SlotType = kind === 'message'
    ? notificationManager.SlotType.SOCIAL_COMMUNICATION
    : notificationManager.SlotType.SERVICE_INFORMATION;
  if (!registeredBannerSlots.has(slotType)) {
    registeredBannerSlots.add(slotType);
    try {
      await notificationManager.addSlot(slotType);
    } catch (_) {
    }
  }
  try {
    const setting = await notificationManager.getNotificationSetting();
    if (setting.notificationEnabled === false || setting.bannerEnabled === false) {
      hilog.warn(logDomain, logTag, '系统通知或横幅权限未开启，后台提醒可能无法弹出 notification=%{public}s banner=%{public}s',
        String(setting.notificationEnabled), String(setting.bannerEnabled));
    }
  } catch (_) {
  }
  let agent: WantAgent | undefined = undefined;
  try {
    const abilityCtx: common.UIAbilityContext = context as common.UIAbilityContext;
    const resolvedBundleName: string =
      abilityCtx.abilityInfo !== undefined && abilityCtx.abilityInfo.bundleName.length > 0
        ? abilityCtx.abilityInfo.bundleName
        : context.applicationInfo.name;
    const resolvedAbilityName: string =
      abilityCtx.abilityInfo !== undefined && abilityCtx.abilityInfo.name.length > 0
        ? abilityCtx.abilityInfo.name
        : 'EntryAbility';
    const info: wantAgent.WantAgentInfo = {
      wants: [{
        bundleName: resolvedBundleName,
        abilityName: resolvedAbilityName,
        parameters: {
          'hcl_quick_action': quickAction
        }
      }],
      actionType: wantAgent.OperationType.START_ABILITY,
      requestCode: kind === 'file' ? incomingFileBannerId : (kind === 'message' ? incomingMessageBannerId : revokedBannerId),
      actionFlags: [wantAgent.WantAgentFlags.UPDATE_PRESENT_FLAG]
    };
    agent = await wantAgent.getWantAgent(info);
  } catch (_) {
    agent = undefined;
  }
  const request: notificationManager.NotificationRequest = {
    id: kind === 'file' ? incomingFileBannerId : (kind === 'message' ? incomingMessageBannerId : revokedBannerId),
    notificationSlotType: slotType,
    tapDismissed: true,
    isAlertOnce: false,
    wantAgent: agent,
    content: {
      notificationContentType: notificationManager.ContentType.NOTIFICATION_CONTENT_BASIC_TEXT,
      normal: {
        title: title,
        text: text
      }
    }
  };
  try {
    await notificationManager.publish(request);
  } catch (error) {
    const msg = error instanceof Error ? error.message : String(error);
    hilog.warn(logDomain, logTag, '发布后台顶部横幅通知失败 kind=%{public}s: %{public}s', kind, msg);
  }
}
