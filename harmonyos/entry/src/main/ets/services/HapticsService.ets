/**
 * @file 鸿蒙线性马达触感反馈服务。
 * 使用 Vibrator 预设质感（需普通权限 ohos.permission.VIBRATE），在 PPT 盲按翻页、
 * 触控板点击和底栏滑块跨格时提供清晰细腻且差异化的触觉确认；硬件不支持或异常时静默忽略。
 */
import { vibrator } from '@kit.SensorServiceKit';
import { hilog } from '@kit.PerformanceAnalysisKit';
import { peekHapticsEnabled } from '../discovery/DeviceSettingsStore';

export type HapticKind = 'tabTick' | 'tapSoft' | 'pptStep' | 'pptAlert' | 'success' | 'warning';

export type HapticSystemDisabledHandler = () => void;

interface CodedError {
  code?: number;
  message?: string;
}

const supportCache: Map<string, boolean> = new Map<string, boolean>();
const systemDisabledHandlers: HapticSystemDisabledHandler[] = [];
let systemDisabledPrompted: boolean = false;

export function registerHapticSystemDisabledHandler(handler: HapticSystemDisabledHandler): void {
  if (systemDisabledHandlers.indexOf(handler) < 0) {
    systemDisabledHandlers.push(handler);
  }
}

export function unregisterHapticSystemDisabledHandler(handler: HapticSystemDisabledHandler): void {
  const index = systemDisabledHandlers.indexOf(handler);
  if (index >= 0) {
    systemDisabledHandlers.splice(index, 1);
  }
}

function readErrorCode(error: Object): number | undefined {
  const coded = error as CodedError;
  return typeof coded.code === 'number' ? coded.code : undefined;
}

function notifySystemHapticDisabledOnce(usage: vibrator.Usage, error: Object): void {
  if (usage !== 'touch' || systemDisabledPrompted) {
    return;
  }
  const code = readErrorCode(error);
  const msg = String(error);
  if (code !== 14600101 && msg.indexOf('Device operation failed') < 0) {
    return;
  }
  systemDisabledPrompted = true;
  const snapshot: HapticSystemDisabledHandler[] = systemDisabledHandlers.slice();
  for (let i = 0; i < snapshot.length; i++) {
    try {
      snapshot[i]();
    } catch (_) {
    }
  }
}

function isPresetSupported(effectId: string): boolean {
  const cached = supportCache.get(effectId);
  if (cached !== undefined) {
    return cached;
  }
  try {
    const supported = vibrator.isSupportEffectSync(effectId);
    supportCache.set(effectId, supported);
    return supported;
  } catch (error) {
    hilog.warn(0x0000, 'HclHaptics', 'isSupportEffectSync failed id=%{public}s err=%{public}s',
      effectId, String(error));
    return false;
  }
}

function triggerTime(durationMs: number, usage: vibrator.Usage, count: number = 1): void {
  try {
    vibrator.startVibration(
      { type: 'time', duration: durationMs },
      { id: 0, usage: usage }
    ).catch((error: Object) => {
      const code = readErrorCode(error);
      hilog.warn(0x0000, 'HclHaptics', 'time vibrate failed ms=%{public}d code=%{public}s err=%{public}s',
        durationMs, code !== undefined ? String(code) : 'n/a', String(error));
      notifySystemHapticDisabledOnce(usage, error);
    });
    if (count > 1) {
      setTimeout(() => {
        try {
          vibrator.startVibration(
            { type: 'time', duration: durationMs },
            { id: 0, usage: usage }
          ).catch(() => {});
        } catch (_) {}
      }, durationMs + 70);
    }
  } catch (error) {
    hilog.warn(0x0000, 'HclHaptics', 'time vibrate threw err=%{public}s', String(error));
    notifySystemHapticDisabledOnce(usage, error as Object);
  }
}

function triggerPreset(
  effectId: string,
  usage: vibrator.Usage,
  fallbackMs: number,
  count: number = 1
): void {
  if (!isPresetSupported(effectId)) {
    triggerTime(fallbackMs, usage, count);
    return;
  }
  try {
    vibrator.startVibration(
      {
        type: 'preset',
        effectId: effectId,
        count: count
      },
      {
        id: 0,
        usage: usage
      }
    ).catch((error: Object) => {
      const code = readErrorCode(error);
      hilog.warn(0x0000, 'HclHaptics', 'preset vibrate failed id=%{public}s code=%{public}s err=%{public}s',
        effectId, code !== undefined ? String(code) : 'n/a', String(error));
      triggerTime(fallbackMs, usage, count);
    });
  } catch (error) {
    hilog.warn(0x0000, 'HclHaptics', 'preset vibrate threw id=%{public}s err=%{public}s',
      effectId, String(error));
    triggerTime(fallbackMs, usage, count);
  }
}

export function playHaptic(kind: HapticKind): void {
  if (!peekHapticsEnabled()) {
    return;
  }
  switch (kind) {
    case 'tabTick':
      triggerPreset('haptic.effect.soft', 'touch', 16, 1);
      break;
    case 'tapSoft':
      triggerPreset('haptic.effect.soft', 'touch', 18, 1);
      break;
    case 'pptStep':
      // PPT 翻页：优先清脆预设短震，不支持或失败自动降级 32ms 时长震动。
      triggerPreset('haptic.effect.sharp', 'touch', 32, 1);
      break;
    case 'pptAlert':
      // 黑屏/退出放映：强震动双脉冲，防误触。
      triggerPreset('haptic.effect.hard', 'touch', 48, 2);
      break;
    case 'success':
      triggerPreset('haptic.notice.success', 'notification', 28, 1);
      break;
    case 'warning':
      triggerPreset('haptic.notice.warning', 'notification', 45, 2);
      break;
  }
}
