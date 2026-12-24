/**
 * @file 鸿蒙线性马达触感反馈服务。
 * 使用 Vibrator 预设质感（需普通权限 ohos.permission.VIBRATE），在 PPT 盲按翻页、
 * 触控板点击和底栏滑块跨格时提供清晰细腻且差异化的触觉确认；硬件不支持或异常时静默忽略。
 */
import { vibrator } from '@kit.SensorServiceKit';

export type HapticKind = 'tabTick' | 'tapSoft' | 'pptStep' | 'pptAlert' | 'success' | 'warning';

function triggerPreset(effectId: string, usage: vibrator.Usage, count: number = 1): void {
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
    ).catch(() => {
    });
  } catch (_) {
    // 模拟器或无线性马达设备静默降级
  }
}

export function playHaptic(kind: HapticKind): void {
  switch (kind) {
    case 'tabTick':
      triggerPreset('haptic.effect.soft', 'touch', 1);
      break;
    case 'tapSoft':
      triggerPreset('haptic.effect.soft', 'touch', 1);
      break;
    case 'pptStep':
      // PPT 翻页：高频清脆短震，答辩盲按也能确认翻页触发
      triggerPreset('haptic.effect.sharp', 'physicalFeedback', 1);
      break;
    case 'pptAlert':
      // 黑屏/退出放映：中频双震，防误触
      triggerPreset('haptic.effect.hard', 'physicalFeedback', 2);
      break;
    case 'success':
      triggerPreset('haptic.notice.success', 'notification', 1);
      break;
    case 'warning':
      triggerPreset('haptic.notice.warning', 'notification', 1);
      break;
  }
}
