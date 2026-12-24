/**
 * @file 反向分享下载面板组件。
 * 负责与 Windows 反向分享下载相关的完整交互：查找并展示分享元数据、
 * 断点续传下载与进度反馈、取消与清理，以及完成后引导保存文件。
 */
import { BusinessError } from '@kit.BasicServicesKit';
import { picker } from '@kit.CoreFileKit';
import { DownloadOffer, findDownloadOffer } from './DownloadConnection';
import { pillGlass } from '../components/ImmersiveGlass';
import { formatTransferBytes, recordFileTransferHistory } from '../services/TransferHistoryStore';
import {
  acquireDirectDownloadDirectory,
  ActiveDownloadSnapshot,
  clearDownload,
  consumeLastDownloadNotice,
  DownloadDraft,
  getActiveDownloadSnapshot,
  loadDownloadDraft,
  requestCancelActiveDownload,
  saveDownloadDraft,
  saveDownloadedFile,
  startOrAttachDownload,
  subscribeActiveDownload
} from './DownloadTask';

const noSpaceLeftCode = 13900025;

function formatOfferBytes(bytes: number): string {
  if (bytes < 1024) {
    return `${bytes} 字节`;
  }
  if (bytes < 1024 * 1024) {
    return `${(bytes / 1024).toFixed(1)} KB（${bytes} 字节）`;
  }
  if (bytes < 1024 * 1024 * 1024) {
    return `${(bytes / (1024 * 1024)).toFixed(2)} MB（${bytes} 字节）`;
  }
  return `${(bytes / (1024 * 1024 * 1024)).toFixed(2)} GB（${bytes} 字节）`;
}

/**
 * 反向分享下载面板组件：管理分享查找、下载续传、校验与保存的界面状态与流程。
 */
@Component
export struct DownloadPanel {
  @Prop @Watch('restoreDownload') deviceId: string = '';
  @Prop blocked: boolean = false;
  @Prop autoFindOnAppear: boolean = false;
  @Link working: boolean;
  @State private draft: DownloadDraft | undefined = undefined;
  @State private offer: DownloadOffer | undefined = undefined;
  @State private status: string = '';
  @State private statusKind: 'info' | 'warning' | 'success' = 'info';
  @State private savedBytes: number = 0;
  @State private verified: boolean = false;
  @State private loading: boolean = true;
  @State private downloading: boolean = false;
  @State private cancelling: boolean = false;
  private disposed: boolean = false;
  private unsubscribeActive: (() => void) | undefined = undefined;

  aboutToAppear(): void {
    this.disposed = false;
    this.restoreDownload();
  }

  aboutToDisappear(): void {
    this.disposed = true;
    this.detachActiveSubscription();
  }

  private detachActiveSubscription(): void {
    if (this.unsubscribeActive !== undefined) {
      this.unsubscribeActive();
      this.unsubscribeActive = undefined;
    }
  }

  private applyActiveSnapshot(snap: ActiveDownloadSnapshot): void {
    if (this.disposed || snap.deviceId !== this.deviceId) {
      return;
    }
    if (snap.active) {
      this.draft = snap.draft;
      this.offer = snap.draft.offer;
      this.savedBytes = snap.savedBytes;
      this.verified = false;
      this.downloading = true;
      this.working = true;
      this.cancelling = snap.cancelling;
      this.status = snap.status;
      this.statusKind = snap.statusKind;
      return;
    }
    this.detachActiveSubscription();
    this.downloading = false;
    this.cancelling = false;
    this.working = false;
    if (snap.shouldResetDraft) {
      this.reset();
    } else if (snap.outcome === 'verified') {
      this.draft = snap.draft;
      this.offer = snap.draft.offer;
      this.savedBytes = snap.savedBytes;
      this.verified = true;
    } else {
      this.draft = snap.draft;
      this.offer = snap.draft.offer;
      this.savedBytes = snap.savedBytes;
    }
    if (snap.toastWarning) {
      this.notifyWarning(snap.status);
    } else {
      this.status = snap.status;
      this.statusKind = snap.statusKind;
    }
  }

  private attachToActiveDownload(deviceId: string): void {
    if (this.disposed || deviceId !== this.deviceId) {
      return;
    }
    this.detachActiveSubscription();
    const current = getActiveDownloadSnapshot(deviceId);
    if (current === undefined) {
      return;
    }
    this.applyActiveSnapshot(current);
    this.unsubscribeActive = subscribeActiveDownload(deviceId, (snap: ActiveDownloadSnapshot) => {
      this.applyActiveSnapshot(snap);
    });
  }

  private async restoreDownload(): Promise<void> {
    this.detachActiveSubscription();
    this.reset();
    this.downloading = false;
    this.working = false;
    this.loading = true;
    const device = this.deviceId;
    const active = getActiveDownloadSnapshot(device);
    if (active !== undefined) {
      this.attachToActiveDownload(device);
      this.loading = false;
      return;
    }
    try {
      const context = this.getUIContext().getHostContext();
      if (context !== undefined) {
        const draft = await loadDownloadDraft(context, device);
        if (!this.disposed && this.deviceId === device) {
          const raceActive = getActiveDownloadSnapshot(device);
          if (raceActive !== undefined) {
            this.attachToActiveDownload(device);
          } else {
            const lastNotice = consumeLastDownloadNotice(device);
            if (draft !== undefined) {
              this.draft = draft;
              this.offer = draft.offer;
              this.savedBytes = draft.offset;
              this.verified = draft.verified;
              if (lastNotice !== undefined && lastNotice.status.length > 0 &&
                lastNotice.draft.offer.offerId === draft.offer.offerId) {
                this.status = lastNotice.status;
                this.statusKind = lastNotice.statusKind;
              }
            } else if (lastNotice !== undefined && lastNotice.status.length > 0) {
              this.status = lastNotice.status;
              this.statusKind = lastNotice.statusKind;
            }
          }
        }
      }
    } catch (_) {
      if (!this.disposed && this.deviceId === device) {
        this.status = '暂时无法读取上次的下载任务。';
      }
    } finally {
      if (!this.disposed && this.deviceId === device) {
        this.loading = false;
        if (this.autoFindOnAppear && !this.blocked && !this.working &&
          this.offer === undefined && this.draft === undefined && device.length > 0) {
          this.findShare();
        }
      }
    }
  }

  private reset(): void {
    this.draft = undefined;
    this.offer = undefined;
    this.status = '';
    this.statusKind = 'info';
    this.savedBytes = 0;
    this.verified = false;
    this.cancelling = false;
  }

  private notifyWarning(msg: string): void {
    this.status = msg;
    this.statusKind = 'warning';
    try {
      this.getUIContext().getPromptAction().showToast({ message: msg, duration: 2500 });
    } catch (_) {}
  }

  private async findShare(): Promise<void> {
    if (this.blocked || this.working || this.loading || this.draft !== undefined) {
      return;
    }
    const previousFileName: string = this.offer !== undefined ? this.offer.fileName : '';
    this.working = true;
    this.status = '正在查找 Windows 分享…';
    this.statusKind = 'info';
    this.offer = undefined;
    try {
      this.offer = await findDownloadOffer(this.deviceId);
      if (this.offer === undefined) {
        if (previousFileName.length > 0) {
          this.notifyWarning(`分享已失效：「${previousFileName}」已被电脑端取消，请等待电脑重新分享后再试。`);
        } else {
          this.status = 'Windows 暂无可下载的分享。';
          this.statusKind = 'info';
        }
      } else {
        this.status = '';
      }
    } catch (error) {
      this.status = (error as Error).message || '暂时无法查找分享。';
      this.statusKind = 'warning';
    } finally {
      this.working = false;
    }
  }

  private async startDownload(): Promise<void> {
    const context = this.getUIContext().getHostContext();
    const offer = this.offer;
    const targetDevice = this.deviceId;
    if (context === undefined || this.blocked || this.working || offer === undefined || this.verified) {
      return;
    }
    if (getActiveDownloadSnapshot(targetDevice) !== undefined) {
      this.attachToActiveDownload(targetDevice);
      return;
    }
    // 挑选下载目录阶段仅置 working=true、不置 downloading=true，避免取消按钮在目录选择前无响应；
    // 且目录选择器返回后严格复核 disposed 与并发活动任务，防止旧实例覆盖新活动下载草稿或泄漏监听器。
    this.working = true;
    this.status = '正在准备下载…';
    this.statusKind = 'info';
    let launched = false;
    try {
      let existing = this.draft;
      if (existing === undefined) {
        const directDir = await acquireDirectDownloadDirectory(context);
        if (this.disposed || this.deviceId !== targetDevice) {
          return;
        }
        if (getActiveDownloadSnapshot(targetDevice) !== undefined) {
          launched = true;
          this.attachToActiveDownload(targetDevice);
          return;
        }
        const created: DownloadDraft = { deviceId: targetDevice, offer, offset: 0, verified: false };
        if (directDir !== undefined) {
          created.targetDirPath = directDir;
        }
        await saveDownloadDraft(context, created);
        if (this.disposed || this.deviceId !== targetDevice) {
          return;
        }
        if (getActiveDownloadSnapshot(targetDevice) !== undefined) {
          launched = true;
          this.attachToActiveDownload(targetDevice);
          return;
        }
        this.draft = created;
        existing = created;
      } else if (existing.offset === 0 && (existing.targetDirPath === undefined || existing.targetDirPath.length === 0)) {
        const directDir = await acquireDirectDownloadDirectory(context);
        if (this.disposed || this.deviceId !== targetDevice) {
          return;
        }
        if (getActiveDownloadSnapshot(targetDevice) !== undefined) {
          launched = true;
          this.attachToActiveDownload(targetDevice);
          return;
        }
        if (directDir !== undefined) {
          existing.targetDirPath = directDir;
          existing.partFilePath = undefined;
          await saveDownloadDraft(context, existing);
        }
      }
      if (existing === undefined || this.disposed || this.deviceId !== targetDevice) {
        return;
      }
      const initialSnap = startOrAttachDownload(context, existing);
      if (initialSnap.active) {
        launched = true;
        this.attachToActiveDownload(existing.deviceId);
      } else {
        this.applyActiveSnapshot(initialSnap);
      }
    } catch (error) {
      if (!this.disposed) {
        if ((error as BusinessError).code === noSpaceLeftCode) {
          this.status = '手机存储空间不足。释放空间后可继续下载。';
          this.statusKind = 'warning';
        } else {
          this.status = (error as Error).message || '无法启动下载，请重试。';
          this.statusKind = 'warning';
        }
      }
    } finally {
      if (!launched && !this.disposed) {
        this.downloading = false;
        this.cancelling = false;
        this.working = false;
      }
    }
  }

  private async cancelDownload(): Promise<void> {
    const context = this.getUIContext().getHostContext();
    if (getActiveDownloadSnapshot(this.deviceId) !== undefined) {
      if (this.unsubscribeActive === undefined) {
        this.attachToActiveDownload(this.deviceId);
      }
      if (requestCancelActiveDownload(this.deviceId)) {
        this.cancelling = true;
        this.status = '正在取消下载…';
        this.statusKind = 'info';
        return;
      }
    }
    if (this.blocked || this.working || context === undefined) {
      return;
    }
    this.working = true;
    try {
      if (this.draft !== undefined) {
        await clearDownload(context, this.draft);
      }
      this.reset();
      this.status = '已取消下载。';
    } catch (_) {
      this.status = '暂时无法清理下载任务，请重试取消。';
    } finally {
      this.working = false;
    }
  }

  private async chooseDestination(): Promise<void> {
    const context = this.getUIContext().getHostContext();
    const draft = this.draft;
    if (context === undefined || draft === undefined || this.working || this.blocked || !this.verified) {
      return;
    }
    this.working = true;
    try {
      const options = new picker.DocumentSaveOptions();
      options.newFileNames = [draft.offer.fileName];
      const selected = await new picker.DocumentViewPicker(context).save(options);
      if (selected.length === 0) {
        return;
      }
      this.status = '正在保存已校验的文件…';
      await saveDownloadedFile(context, draft, selected[0]);
      await recordFileTransferHistory(
        context,
        'received',
        draft.offer.fileName,
        draft.offer.size,
        draft.deviceId,
        '已另存至手机指定位置 · SHA-256 校验通过'
      ).catch((): void => {});
      await clearDownload(context, this.draft);
      this.reset();
      this.status = '已保存文件。';
      this.statusKind = 'success';
    } catch (error) {
      this.status = (error as BusinessError).code === noSpaceLeftCode
        ? '保存位置空间不足，请释放空间或选择其他位置。' : '保存未完成，请检查保存位置后重试。';
      this.statusKind = 'warning';
    } finally {
      this.working = false;
    }
  }

  private stateBadgeLabel(): string {
    if (this.verified) {
      return '校验通过 · 待保存';
    }
    if (this.downloading) {
      return this.cancelling ? '正在取消' : '正在下载';
    }
    if (this.draft !== undefined) {
      return '下载中断 · 可继续';
    }
    return '等待下载';
  }

  private progressPercent(size: number): number {
    if (size <= 0) {
      return this.verified ? 100 : 0;
    }
    return Math.min(100, Math.max(0, Math.floor((this.savedBytes * 100) / size)));
  }

  build() {
    Column({ space: 10 }) {
      if (this.offer === undefined) {
        Button(this.working ? '正在查找电脑分享…' : '查找电脑当前分享')
          .id('download-find')
          .width('100%')
          .height(40)
          .attributeModifier(pillGlass((!this.working && !this.blocked && !this.loading) ? 'primary' : 'disabled'))
          .fontColor('#FFFFFF')
          .enabled(!this.working && !this.blocked && !this.loading)
          .onClick(() => { this.findShare(); })
      } else {
        Row({ space: 8 }) {
          Text(this.stateBadgeLabel())
            .fontSize(11)
            .fontColor($r('app.color.brand_primary'))
            .backgroundColor($r('app.color.brand_soft_bg'))
            .padding({ left: 8, right: 8, top: 3, bottom: 3 })
            .borderRadius(4)
          Blank()
          if (this.draft === undefined && !this.verified) {
            Button('刷新分享')
              .id('download-refresh')
              .fontSize(12)
              .height(28)
              .attributeModifier(pillGlass((!this.working && !this.blocked && !this.loading) ? 'secondary' : 'disabled'))
              .fontColor($r('app.color.btn_secondary_text'))
              .enabled(!this.working && !this.blocked && !this.loading)
              .onClick(() => { this.findShare(); })
          }
        }
        .width('100%')

        Text(this.offer.fileName)
          .id('download-file-name')
          .fontSize(16)
          .fontWeight(FontWeight.Medium)
          .fontColor($r('app.color.text_primary'))

        Text(`文件大小：${formatOfferBytes(this.offer.size)}`)
          .id('download-file-size')
          .fontSize(13)
          .fontColor($r('app.color.text_secondary'))

        if (this.draft !== undefined || this.downloading || this.verified) {
          Progress({ value: this.progressPercent(this.offer.size), total: 100 })
            .width('100%')
            .color($r('app.color.brand_primary'))
          Text(`手机已接收 ${formatTransferBytes(this.savedBytes)} / ${formatTransferBytes(this.offer.size)}（${this.progressPercent(this.offer.size)}%）`)
            .id('download-progress')
            .fontSize(13)
            .fontColor($r('app.color.text_secondary'))
        }
        Row({ space: 10 }) {
          if (this.verified) {
            Button('选择保存位置')
              .id('download-save')
              .layoutWeight(1)
              .height(38)
              .attributeModifier(pillGlass((!this.working && !this.blocked) ? 'primary' : 'disabled'))
              .fontColor('#FFFFFF')
              .enabled(!this.working && !this.blocked)
              .onClick(() => { this.chooseDestination(); })
          } else {
            Button(this.downloading ? '正在下载…' : (this.draft === undefined ? '下载到手机' : '继续下载'))
              .id('download-start')
              .layoutWeight(1)
              .height(38)
              .attributeModifier(pillGlass((!this.working && !this.blocked) ? 'primary' : 'disabled'))
              .fontColor('#FFFFFF')
              .enabled(!this.working && !this.blocked)
              .onClick(() => { this.startDownload(); })
          }
          Button(this.draft === undefined && !this.downloading ? '暂不接收' : '取消下载')
            .id('download-cancel')
            .layoutWeight(1)
            .height(38)
            .attributeModifier(pillGlass(((this.downloading && !this.cancelling) || (!this.working && !this.blocked)) ? 'secondary' : 'disabled'))
            .fontColor($r('app.color.btn_secondary_text'))
            .enabled((this.downloading && !this.cancelling) || (!this.working && !this.blocked))
            .onClick(() => { this.cancelDownload(); })
        }
        .width('100%')
      }
      if (this.status.length > 0) {
        Column() {
          Text(this.status)
            .id('download-status')
            .fontSize(this.statusKind === 'info' ? 13 : 14)
            .fontWeight(this.statusKind === 'info' ? FontWeight.Normal : FontWeight.Medium)
            .fontColor(this.statusKind === 'warning' ? $r('app.color.status_danger_fg')
              : (this.statusKind === 'success' ? $r('app.color.status_success_fg') : $r('app.color.text_secondary')))
        }
        .width('100%')
        .alignItems(HorizontalAlign.Start)
        .padding(12)
        .borderRadius(8)
        .backgroundColor(this.statusKind === 'warning' ? $r('app.color.status_danger_bg')
          : (this.statusKind === 'success' ? $r('app.color.status_success_bg') : $r('app.color.card_subtle_bg')))
        .border(this.statusKind === 'warning' ? { width: 1, color: $r('app.color.status_danger_border') }
          : (this.statusKind === 'success' ? { width: 1, color: $r('app.color.status_success_border') }
            : { width: 0, color: '#00000000' }))
      }
    }
    .width('100%')
    .alignItems(HorizontalAlign.Start)
  }
}
