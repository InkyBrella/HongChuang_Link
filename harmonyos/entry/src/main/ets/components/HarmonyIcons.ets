/**
 * @file 鸿蒙原生系统符号图标封装（SymbolGlyph，基于 vp 单位自动适配任意屏幕密度与深浅色语义色）。
 */
@Component
export struct HarmonyIcon {
  @Prop name: string = 'devices';
  @Prop iconSize: number = 22;
  @Prop iconColor: ResourceColor = $r('app.color.text_primary');
  @Prop strokeWidthValue: number = 1.8;

  private symbolResource(): Resource {
    switch (this.name) {
      case 'devices':
        return $r('sys.symbol.pc_and_phone_fill');
      case 'transfer':
        return $r('sys.symbol.arrow_left_arrow_right');
      case 'download':
        return $r('sys.symbol.arrow_down_to_line');
      case 'upload':
        return $r('sys.symbol.arrow_up_to_line');
      case 'message':
        return $r('sys.symbol.text_clipboard');
      case 'screen':
        return $r('sys.symbol.statusbar_cast');
      case 'settings':
        return $r('sys.symbol.gearshape');
      case 'phone':
        return $r('sys.symbol.phone');
      case 'laptop':
        return $r('sys.symbol.computer');
      case 'qr':
        return $r('sys.symbol.qrcode');
      case 'camera':
        return $r('sys.symbol.camera');
      case 'remote':
        return $r('sys.symbol.hand_tap');
      default:
        return $r('sys.symbol.plus');
    }
  }

  build() {
    SymbolGlyph(this.symbolResource())
      .fontSize(this.iconSize)
      .fontColor([this.iconColor])
      .fontWeight(this.strokeWidthValue >= 2.0 ? FontWeight.Medium : FontWeight.Regular)
      .renderingStrategy(SymbolRenderingStrategy.SINGLE)
  }
}
