/**
 * @file 鸿窗互联 2×2 桌面万能服务卡片。
 * 展示默认电脑名称与在线状态，并提供「发文件」「PPT 遥控」一键直达按钮。
 */
const widgetCardStorage = new LocalStorage();

@Entry(widgetCardStorage)
@Component
struct HongChuangCard {
  @LocalStorageProp('computerName') computerName: string = '鸿窗互联';
  @LocalStorageProp('isOnline') isOnline: boolean = false;
  @LocalStorageProp('needsRepairing') needsRepairing: boolean = false;
  @LocalStorageProp('statusLabel') statusLabel: string = '轻点进入应用';

  private jumpAction(action: string): void {
    postCardAction(this, {
      action: 'router',
      abilityName: 'EntryAbility',
      params: {
        hcl_quick_action: action
      }
    });
  }

  build() {
    Column({ space: 6 }) {
      // 顶部：小图标 + 连接状态
      Row({ space: 6 }) {
        Image($r('app.media.app_icon'))
          .width(20)
          .height(20)
          .borderRadius(5)
          .objectFit(ImageFit.Contain)
        Circle()
          .width(7)
          .height(7)
          .fill(this.needsRepairing ? '#F87171' : (this.isOnline ? '#4ADE80' : '#94A3B8'))
        Text(this.statusLabel)
          .fontSize(10)
          .fontColor(this.needsRepairing ? '#FCA5A5' : (this.isOnline ? '#F1F5F9' : '#CBD5E1'))
          .maxLines(1)
          .textOverflow({ overflow: TextOverflow.Ellipsis })
          .layoutWeight(1)
      }
      .width('100%')
      .alignItems(VerticalAlign.Center)
      .onClick(() => this.jumpAction('Home'))

      // 全宽显示默认电脑名称，避免在 2×2 卡片中被截断
      Text(this.computerName)
        .width('100%')
        .fontSize(12)
        .fontWeight(FontWeight.Bold)
        .fontColor('#F1F5F9')
        .maxLines(1)
        .textOverflow({ overflow: TextOverflow.Ellipsis })
        .onClick(() => this.jumpAction('Home'))

      Blank()

      // 底部：两行全宽胶囊直达按钮，避开 Button 默认大内边距导致的文字省略
      Row() {
        Text('发送文件')
          .fontSize(12)
          .fontWeight(FontWeight.Medium)
          .fontColor('#FFFFFF')
          .maxLines(1)
          .textOverflow({ overflow: TextOverflow.Ellipsis })
      }
      .width('100%')
      .height(30)
      .borderRadius(999)
      .backgroundColor('#0A59F7')
      .justifyContent(FlexAlign.Center)
      .alignItems(VerticalAlign.Center)
      .onClick(() => this.jumpAction('SendFile'))

      Row() {
        Text('PPT 遥控')
          .fontSize(12)
          .fontWeight(FontWeight.Medium)
          .fontColor('#E2E8F0')
          .maxLines(1)
          .textOverflow({ overflow: TextOverflow.Ellipsis })
      }
      .width('100%')
      .height(30)
      .borderRadius(999)
      .backgroundColor('#2BFFFFFF')
      .justifyContent(FlexAlign.Center)
      .alignItems(VerticalAlign.Center)
      .onClick(() => this.jumpAction('RemoteControl'))
    }
    .width('100%')
    .height('100%')
    .padding(12)
    .linearGradient({
      angle: 155,
      colors: [
        ['#0B1220', 0.0],
        ['#123261', 0.6],
        ['#195A9C', 1.0]
      ]
    })
    .justifyContent(FlexAlign.SpaceBetween)
  }
}
