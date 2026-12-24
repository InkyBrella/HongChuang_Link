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
    Column({ space: 10 }) {
      // 顶部：应用图标 + 状态圆点
      Row({ space: 8 }) {
        Image($r('app.media.app_icon'))
          .width(26)
          .height(26)
          .borderRadius(7)
          .objectFit(ImageFit.Contain)
        Column({ space: 1 }) {
          Text(this.computerName)
            .fontSize(13)
            .fontWeight(FontWeight.Bold)
            .fontColor('#F1F5F9')
            .maxLines(1)
            .textOverflow({ overflow: TextOverflow.Ellipsis })
          Row({ space: 4 }) {
            Circle()
              .width(6)
              .height(6)
              .fill(this.isOnline ? '#4ADE80' : '#94A3B8')
            Text(this.statusLabel)
              .fontSize(10)
              .fontColor('#CBD5E1')
              .maxLines(1)
              .textOverflow({ overflow: TextOverflow.Ellipsis })
          }
        }
        .layoutWeight(1)
        .alignItems(HorizontalAlign.Start)
      }
      .width('100%')
      .alignItems(VerticalAlign.Center)
      .onClick(() => this.jumpAction('Home'))

      Blank()

      // 底部：两个高频一键直达胶囊按钮
      Row({ space: 8 }) {
        Button('发文件', { type: ButtonType.Capsule })
          .layoutWeight(1)
          .height(34)
          .fontSize(12)
          .fontWeight(FontWeight.Medium)
          .fontColor('#FFFFFF')
          .backgroundColor('#0A59F7')
          .onClick(() => this.jumpAction('SendFile'))
        Button('PPT遥控', { type: ButtonType.Capsule })
          .layoutWeight(1)
          .height(34)
          .fontSize(12)
          .fontWeight(FontWeight.Medium)
          .fontColor('#E2E8F0')
          .backgroundColor('#33FFFFFF')
          .onClick(() => this.jumpAction('RemoteControl'))
      }
      .width('100%')
    }
    .width('100%')
    .height('100%')
    .padding(14)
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
