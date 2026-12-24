/**
 * @file 鸿蒙原生沉浸光感与胶囊修饰器：
 * 1. FloatingTabsModifier：在 Tabs.barFloatingStyle 上启用 API 26 原生
 *    uiMaterial.ImmersiveMaterial（折射玻璃 + 弹性形变 + 光随指动），低版本降级为自定义毛玻璃胶囊；
 * 2. pillGlass(variant)：全应用胶囊按钮统一修饰器（因 HarmonyOS 7.0.0(26.0.1) 真机实测普通页面
 *    Button.systemMaterial 不渲染沉浸折射与光随指动着色器，故保留精准语义底色与 0.96 按压缩放，
 *    禁用态不触发形变）。
 */
import { uiMaterial } from '@kit.ArkUI';
import { deviceInfo } from '@kit.BasicServicesKit';

let cachedImmersiveSupport: boolean | undefined = undefined;

/**
 * 检测当前设备是否支持 API 26 原生沉浸光感（液态玻璃）材质。
 */
export function isImmersiveGlassSupported(): boolean {
  if (cachedImmersiveSupport !== undefined) {
    return cachedImmersiveSupport;
  }
  let supported: boolean = false;
  if (deviceInfo.apiAvailable('26.0.0')) {
    try {
      supported = uiMaterial.isImmersiveMaterialSupported();
    } catch (_) {
      supported = false;
    }
  }
  cachedImmersiveSupport = supported;
  return supported;
}

/**
 * 原生 Tabs 悬浮沉浸光感修饰器：
 * - 支持 API 26 沉浸材质时：启用 barOverlap + barFloatingStyle + ImmersiveMaterial（THIN + 按压形变 + 光随指动）；
 * - 不支持时：隐藏原生 tabBar（barHeight(0)），交由页面降级显示自定义毛玻璃悬浮胶囊。
 */
export class FloatingTabsModifier implements AttributeModifier<TabsAttribute> {
  private readonly bottomSafeInsetVp: number;

  constructor(bottomSafeInsetVp: number = 0) {
    this.bottomSafeInsetVp = bottomSafeInsetVp;
  }

  applyNormalAttribute(instance: TabsAttribute): void {
    if (deviceInfo.apiAvailable('26.0.0')) {
      try {
        if (isImmersiveGlassSupported()) {
          const lightOpt: uiMaterial.LightEffectOptions = {};
          const material: uiMaterial.ImmersiveMaterial = new uiMaterial.ImmersiveMaterial({
            style: uiMaterial.ImmersiveStyle.THIN,
            applyShadow: true,
            interactive: true,
            lightEffect: lightOpt
          });
          const effectiveBottom = Math.max(0, this.bottomSafeInsetVp || (AppStorage.get<number>('bottomSafeInsetVp') ?? 0));
          instance.barOverlap(true);
          instance.barFloatingStyle({
            barWidth: {
              smallBarWidth: 336,
              mediumBarWidth: 360,
              largeBarWidth: 380
            },
            barSideMargin: 20,
            barBottomMargin: 16 + effectiveBottom,
            maskColor: Color.Transparent,
            maskHeight: 0,
            systemMaterial: material
          });
          return;
        }
      } catch (_) {
        // 运行时异常自动降级到自定义悬浮胶囊
      }
    }
    instance.barHeight(0);
  }
}

export type ImmersivePillVariant =
  'primary' | 'secondary' | 'dangerSoft' | 'dangerSolid' | 'glass' | 'cardOutline' | 'disabled';

function pillBackground(variant: ImmersivePillVariant): ResourceColor {
  switch (variant) {
    case 'primary':
      return $r('app.color.brand_primary');
    case 'dangerSoft':
      return $r('app.color.status_danger_bg');
    case 'dangerSolid':
      return '#D93026';
    case 'glass':
      return $r('app.color.floating_bar_bg');
    case 'cardOutline':
      return $r('app.color.card_bg');
    case 'disabled':
      return $r('app.color.btn_disabled_bg');
    default:
      return $r('app.color.btn_secondary_bg');
  }
}

export class ImmersivePillModifier implements AttributeModifier<ButtonAttribute> {
  private readonly variant: ImmersivePillVariant;

  constructor(variant: ImmersivePillVariant) {
    this.variant = variant;
  }

  applyNormalAttribute(instance: ButtonAttribute): void {
    instance.backgroundColor(pillBackground(this.variant));
    if (this.variant === 'glass') {
      instance.backgroundBlurStyle(BlurStyle.COMPONENT_THIN);
      instance.border({ width: 0.8, color: $r('app.color.floating_bar_border') });
      instance.shadow({ radius: 12, color: $r('app.color.card_shadow'), offsetX: 0, offsetY: 3 });
    } else if (this.variant === 'cardOutline') {
      instance.border({ width: 0.8, color: $r('app.color.card_border') });
    }
    instance.scale({ x: 1.0, y: 1.0 });
  }

  applyPressedAttribute(instance: ButtonAttribute): void {
    if (this.variant === 'disabled') {
      return;
    }
    instance.scale({ x: 0.96, y: 0.96 });
  }
}

const pillModifierCache: Record<string, ImmersivePillModifier> = {
  'primary': new ImmersivePillModifier('primary'),
  'secondary': new ImmersivePillModifier('secondary'),
  'dangerSoft': new ImmersivePillModifier('dangerSoft'),
  'dangerSolid': new ImmersivePillModifier('dangerSolid'),
  'glass': new ImmersivePillModifier('glass'),
  'cardOutline': new ImmersivePillModifier('cardOutline'),
  'disabled': new ImmersivePillModifier('disabled')
};

/**
 * 获取胶囊按钮光效与弹性形变修饰器单例（零重复分配）。
 */
export function pillGlass(variant: ImmersivePillVariant): ImmersivePillModifier {
  return pillModifierCache[variant];
}
