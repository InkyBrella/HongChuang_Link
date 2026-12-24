/**
 * @file 上传面板组件：承载文件选择与断点续传的交互状态。
 * 负责从本地恢复未完成草稿、重选原文件核验、上传/继续上传/取消的
 * 按钮可用性控制，以及 Windows 已确认偏移量的进度展示。
 */
import { common } from '@kit.AbilityKit';
import { picker } from '@kit.CoreFileKit';
import { pillGlass } from '../components/ImmersiveGlass';
import {
  ActiveUploadSnapshot,
  cancelUpload,
  consumeLastUploadNotice,
  getActiveUploadSnapshot,
  hasActiveUpload,
  requestCancelActiveUpload,
  startOrAttachUpload,
  subscribeActiveUpload
} from './UploadClient';
import { loadUploadDraft, saveUploadDraft } from './UploadDraftStore';
import { formatTransferBytes } from '../services/TransferHistoryStore';
import {
  prepareUpload,
  resumeUploadFromReselectedFile,
  tryPersistReadPermission,
  UploadDraft
} from './UploadFile';

interface PendingQueueState {
  uris: string[];
  total: number;
  done: number;
  autoAdvance: boolean;
}

const pendingQueuesByDevice: Map<string, PendingQueueState> = new Map<string, PendingQueueState>();

function getOrEmptyQueue(deviceId: string): PendingQueueState {
  const existing = pendingQueuesByDevice.get(deviceId);
  if (existing !== undefined) {
    return existing;
  }
  return { uris: [], total: 0, done: 0, autoAdvance: false };
}

function setDeviceQueue(deviceId: string, state: PendingQueueState): void {
  if (deviceId.length === 0) {
    return;
  }
  if (state.uris.length === 0 && state.total === 0) {
    pendingQueuesByDevice.delete(deviceId);
  } else {
    pendingQueuesByDevice.set(deviceId, state);
  }
}

/** 系统分享直投结果：是否已自动启动、追加到待发队列的文件数，以及面向用户的提示文案。 */
export interface IncomingUploadEnqueueResult {
  started: boolean;
  queuedCount: number;
  appendedToActive: boolean;
  message: string;
}

/**
 * 将系统分享的一组文件 URI 直投默认电脑：
 * - 无进行中上传时，持久化读权限 → 准备首个草稿并立即启动 → 其余 URI 入队（autoAdvance）；
 * - 已有上传进行中时，绝不顶掉当前任务，仅把新分享的文件安全追加到该设备待发队列末尾。
 */
export async function enqueueIncomingUploadUris(context: common.Context, deviceId: string,
  fileUris: string[]): Promise<IncomingUploadEnqueueResult> {
  const uniqueUris: string[] = [];
  for (let index = 0; index < fileUris.length; index++) {
    const uri: string = fileUris[index];
    if (uri.length > 0 && uniqueUris.indexOf(uri) < 0) {
      uniqueUris.push(uri);
    }
  }
  if (deviceId.length === 0 || uniqueUris.length === 0) {
    return {
      started: false,
      queuedCount: 0,
      appendedToActive: false,
      message: '未找到可发送的分享文件。'
    };
  }
  for (let index = 0; index < uniqueUris.length; index++) {
    try {
      await tryPersistReadPermission(uniqueUris[index]);
    } catch (_) {
    }
  }

  if (hasActiveUpload(deviceId)) {
    const existing = getOrEmptyQueue(deviceId);
    const combinedUris: string[] = existing.uris.slice();
    for (let index = 0; index < uniqueUris.length; index++) {
      if (combinedUris.indexOf(uniqueUris[index]) < 0) {
        combinedUris.push(uniqueUris[index]);
      }
    }
    const baseTotal: number = existing.total > 0 ? existing.total : 1;
    setDeviceQueue(deviceId, {
      uris: combinedUris,
      total: baseTotal + combinedUris.length - existing.uris.length,
      done: existing.done,
      autoAdvance: true
    });
    return {
      started: false,
      queuedCount: combinedUris.length,
      appendedToActive: true,
      message: `当前有文件正在上传，已将 ${uniqueUris.length} 个新文件追加到待发队列（还有 ${combinedUris.length} 个待发）。`
    };
  }

  try {
    try {
      const prevDraft = await loadUploadDraft(context, deviceId);
      if (prevDraft !== undefined && prevDraft.createAttempted) {
        await cancelUpload(prevDraft);
      }
    } catch (_) {
    }
    const firstDraft = await prepareUpload(uniqueUris[0], deviceId);
    await saveUploadDraft(context, firstDraft);
    const restUris: string[] = uniqueUris.slice(1);
    setDeviceQueue(deviceId, {
      uris: restUris,
      total: uniqueUris.length,
      done: 0,
      autoAdvance: restUris.length > 0
    });
    const snapshot = startOrAttachUpload(context, firstDraft, context.applicationInfo.debug);
    return {
      started: snapshot.active,
      queuedCount: restUris.length,
      appendedToActive: false,
      message: restUris.length > 0
        ? `已开始直投 ${uniqueUris.length} 个文件，其余 ${restUris.length} 个将按顺序自动发送。`
        : '已开始直投分享文件。'
    };
  } catch (_) {
    return {
      started: false,
      queuedCount: 0,
      appendedToActive: false,
      message: '无法读取分享的文件，请重试。'
    };
  }
}

/** 上传面板：以 draft / attempted / offsetKnown 等状态驱动断点续传交互、传输中取消与页面重建自动附着。 */
@Component
export struct UploadPanel {
  @Prop @Watch('restoreSelection') deviceId: string = '';
  @Prop pairingBusy: boolean = false;
  @Link working: boolean;
  @State private draft: UploadDraft | undefined = undefined;
  @State private status: string = '';
  @State private confirmed: number = 0;
  @State private attempted: boolean = false;
  @State private restoring: boolean = true;
  @State private offsetKnown: boolean = true;
  @State private uploading: boolean = false;
  @State private cancelling: boolean = false;
  @State private pendingUris: string[] = [];
  @State private queueTotal: number = 0;
  @State private queueDone: number = 0;
  private autoAdvanceQueue: boolean = false;
  private disposed: boolean = false;
  private unsubscribeActive: (() => void) | undefined = undefined;

  private syncQueueFromStore(deviceId: string): void {
    const q = getOrEmptyQueue(deviceId);
    this.pendingUris = q.uris.slice();
    this.queueTotal = q.total;
    this.queueDone = q.done;
    this.autoAdvanceQueue = q.autoAdvance;
  }

  private persistQueueState(): void {
    setDeviceQueue(this.deviceId, {
      uris: this.pendingUris.slice(),
      total: this.queueTotal,
      done: this.queueDone,
      autoAdvance: this.autoAdvanceQueue
    });
  }

  private clearQueueState(): void {
    this.pendingUris = [];
    this.queueTotal = 0;
    this.queueDone = 0;
    this.autoAdvanceQueue = false;
    pendingQueuesByDevice.delete(this.deviceId);
  }

  aboutToAppear(): void {
    this.disposed = false;
    this.restoreSelection();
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

  private applyActiveSnapshot(snap: ActiveUploadSnapshot): void {
    if (this.disposed || snap.deviceId !== this.deviceId) {
      return;
    }
    if (snap.active) {
      this.draft = snap.draft;
      this.confirmed = snap.confirmedOffset;
      this.offsetKnown = snap.offsetKnown;
      this.attempted = true;
      this.uploading = true;
      this.working = true;
      this.cancelling = snap.cancelling;
      this.status = snap.status;
      return;
    }
    this.detachActiveSubscription();
    this.uploading = false;
    this.cancelling = false;
    this.working = false;
    if (snap.outcome === 'completed') {
      if (this.autoAdvanceQueue && this.pendingUris.length > 0) {
        this.queueDone += 1;
        this.persistQueueState();
        this.advanceQueueNext(snap.completedFileName);
      } else {
        const finishedBatchTotal = this.queueTotal;
        this.clearQueueState();
        this.clearSelection();
        this.status = finishedBatchTotal > 1
          ? `全部 ${finishedBatchTotal} 个文件已发送到电脑收件箱。`
          : snap.status;
      }
    } else if (snap.outcome === 'cancelled') {
      const hadPending = this.pendingUris.length > 0;
      this.clearQueueState();
      this.clearSelection();
      this.status = hadPending ? '已取消当前上传并清空剩余待发队列。' : snap.status;
    } else {
      this.autoAdvanceQueue = false;
      this.persistQueueState();
      this.draft = snap.draft;
      this.confirmed = snap.confirmedOffset;
      this.offsetKnown = snap.offsetKnown;
      this.attempted = snap.draft.createAttempted;
      this.status = this.pendingUris.length > 0
        ? `${snap.status}（剩余 ${this.pendingUris.length} 个文件仍保留在队列中，可点击「继续上传」恢复）`
        : snap.status;
    }
  }

  private attachToActiveUpload(deviceId: string): void {
    if (this.disposed || deviceId !== this.deviceId) {
      return;
    }
    this.detachActiveSubscription();
    const current = getActiveUploadSnapshot(deviceId);
    if (current === undefined) {
      return;
    }
    this.applyActiveSnapshot(current);
    this.unsubscribeActive = subscribeActiveUpload(deviceId, (snap: ActiveUploadSnapshot) => {
      this.applyActiveSnapshot(snap);
    });
  }

  /** 设备切换或组件出现时，优先附着进行中的上传任务，否则从本地恢复未完成上传草稿。 */
  private async restoreSelection(): Promise<void> {
    this.detachActiveSubscription();
    this.clearSelection();
    this.uploading = false;
    this.cancelling = false;
    this.working = false;
    this.restoring = true;
    const requestedDevice = this.deviceId;
    this.syncQueueFromStore(requestedDevice);
    const active = getActiveUploadSnapshot(requestedDevice);
    if (active !== undefined) {
      this.attachToActiveUpload(requestedDevice);
      this.restoring = false;
      return;
    }
    try {
      const context = this.getUIContext().getHostContext();
      if (context === undefined) {
        return;
      }
      const stored = await loadUploadDraft(context, requestedDevice);
      if (!this.disposed && this.deviceId === requestedDevice) {
        const raceActive = getActiveUploadSnapshot(requestedDevice);
        if (raceActive !== undefined) {
          this.attachToActiveUpload(requestedDevice);
        } else {
          const lastNotice = consumeLastUploadNotice(requestedDevice);
          if (stored !== undefined) {
            this.draft = stored;
            this.attempted = stored.createAttempted;
            this.offsetKnown = !stored.createAttempted;
            this.status = lastNotice !== undefined && lastNotice.status.length > 0 &&
              lastNotice.draft.metadata.requestId === stored.metadata.requestId
              ? lastNotice.status
              : '已恢复上传任务。可继续上传，或重新选择原文件。';
          } else if (lastNotice !== undefined && lastNotice.status.length > 0) {
            this.status = lastNotice.status;
          }
        }
      }
    } catch (_) {
      if (!this.disposed && this.deviceId === requestedDevice) {
        this.status = '暂时无法读取上次的上传任务。';
      }
    } finally {
      if (!this.disposed && this.deviceId === requestedDevice) {
        this.restoring = false;
      }
    }
  }

  private clearSelection(): void {
    this.draft = undefined;
    this.status = '';
    this.confirmed = 0;
    this.attempted = false;
    this.offsetKnown = true;
  }

  /** 选择新文件，或重选原文件：重选时先快速核验一致以沿用原断点任务。 */
  private async chooseFile(original?: UploadDraft): Promise<void> {
    const context = this.getUIContext().getHostContext();
    if (this.working || this.pairingBusy || this.restoring || context === undefined) {
      return;
    }
    this.working = true;
    this.status = '';
    try {
      const selection = new picker.DocumentSelectOptions();
      selection.maxSelectNumber = original !== undefined ? 1 : 50;
      const selected = await new picker.DocumentViewPicker(context).select(selection);
      if (selected.length === 0) {
        return;
      }
      if (original !== undefined) {
        this.status = '正在核验原文件…';
        const restored = await resumeUploadFromReselectedFile(selected[0], original);
        await saveUploadDraft(context, restored);
        this.draft = restored;
        this.status = '已验证原文件，可直接从断点继续上传。';
      } else {
        if (this.draft !== undefined && this.draft.createAttempted) {
          // 覆盖旧草稿前先尽力通知电脑取消旧任务，避免远端滞留。
          try {
            await cancelUpload(this.draft);
          } catch (_) {
            // 取消失败不阻塞新文件选择流程。
          }
        }
        this.status = selected.length > 1
          ? `已选中 ${selected.length} 个文件，正在准备第 1 个文件…`
          : '正在计算文件 SHA-256…';
        for (let i = 1; i < selected.length; i++) {
          await tryPersistReadPermission(selected[i]);
        }
        const selectedDraft = await prepareUpload(selected[0], this.deviceId);
        await saveUploadDraft(context, selectedDraft);
        this.draft = selectedDraft;
        this.attempted = false;
        this.confirmed = 0;
        this.offsetKnown = true;
        if (selected.length > 1) {
          this.pendingUris = selected.slice(1);
          this.queueTotal = selected.length;
          this.queueDone = 0;
          this.autoAdvanceQueue = false;
          this.persistQueueState();
          this.status = `已选择 ${selected.length} 个文件，点击下方按钮将按顺序发送。`;
        } else {
          this.clearQueueState();
          this.status = '';
        }
      }
    } catch (err) {
      if (original !== undefined && err instanceof Error && err.message.length > 0) {
        this.status = err.message;
      } else {
        this.status = '无法读取所选文件。请选择可访问且不超过 8 GiB 的本地文件。';
      }
    } finally {
      this.working = false;
    }
  }

  private async advanceQueueNext(previousFileName: string): Promise<void> {
    const context = this.getUIContext().getHostContext();
    const targetDevice = this.deviceId;
    if (context === undefined || this.disposed || this.pendingUris.length === 0) {
      return;
    }
    const nextUri = this.pendingUris[0];
    this.working = true;
    this.draft = undefined;
    this.confirmed = 0;
    this.attempted = false;
    this.offsetKnown = true;
    this.status = previousFileName.length > 0
      ? `已完成「${previousFileName}」，正在准备第 ${this.queueDone + 1} / ${this.queueTotal} 个文件…`
      : `正在准备第 ${this.queueDone + 1} / ${this.queueTotal} 个文件…`;
    try {
      const nextDraft = await prepareUpload(nextUri, targetDevice);
      if (this.disposed || this.deviceId !== targetDevice) {
        return;
      }
      await saveUploadDraft(context, nextDraft);
      this.pendingUris = this.pendingUris.slice(1);
      this.persistQueueState();
      this.draft = nextDraft;
      this.working = false;
      const snap = startOrAttachUpload(context, nextDraft, context.applicationInfo.debug);
      if (snap.active) {
        this.attachToActiveUpload(nextDraft.deviceId);
      } else {
        this.applyActiveSnapshot(snap);
      }
    } catch (_) {
      if (!this.disposed && this.deviceId === targetDevice) {
        this.working = false;
        this.autoAdvanceQueue = false;
        this.persistQueueState();
        this.status = `第 ${this.queueDone + 1} 个文件无法读取，已暂停队列（当前及剩余共 ${this.pendingUris.length} 个未发送）。`;
      }
    }
  }

  /** 发起或继续上传（单写入者后台托管，支持页面切换重附着、传输中取消与多文件队列自动接力）。 */
  private startUpload(): void {
    const draft = this.draft;
    const context = this.getUIContext().getHostContext();
    if (draft === undefined || this.working || this.pairingBusy || this.restoring || context === undefined) {
      return;
    }
    if (this.pendingUris.length > 0) {
      this.autoAdvanceQueue = true;
      this.persistQueueState();
    }
    const snap = startOrAttachUpload(context, draft, context.applicationInfo.debug);
    if (snap.active) {
      this.attachToActiveUpload(draft.deviceId);
    } else {
      this.applyActiveSnapshot(snap);
    }
  }

  /** 取消正在进行或暂停中的远端上传任务并清除本地草稿。 */
  private async discardUpload(): Promise<void> {
    if (getActiveUploadSnapshot(this.deviceId) !== undefined) {
      if (this.unsubscribeActive === undefined) {
        this.attachToActiveUpload(this.deviceId);
      }
      if (requestCancelActiveUpload(this.deviceId)) {
        this.cancelling = true;
        this.status = '正在取消上传并清理电脑端任务…';
        return;
      }
    }
    const draft = this.draft;
    const context = this.getUIContext().getHostContext();
    if (draft === undefined || this.working || this.pairingBusy || this.restoring || context === undefined) {
      return;
    }
    this.working = true;
    try {
      await cancelUpload(draft);
      await saveUploadDraft(context, undefined, draft.deviceId);
      const hadPending = this.pendingUris.length > 0;
      this.clearQueueState();
      this.clearSelection();
      this.status = hadPending ? '已取消上传并清空剩余待发队列。' : '已取消上传。';
    } catch (error) {
      this.status = (error as Error).message || '暂时无法取消上传，请重试。';
    } finally {
      this.working = false;
    }
  }

  private progressPercent(): number {
    if (this.draft === undefined || this.draft.metadata.size <= 0) {
      return 0;
    }
    if (!this.offsetKnown) {
      return 0;
    }
    return Math.min(100, Math.max(0, Math.floor((this.confirmed * 100) / this.draft.metadata.size)));
  }

  private stateBadgeLabel(): string {
    if (this.cancelling) {
      return '正在取消';
    }
    if (this.uploading) {
      return `正在上传 · ${this.progressPercent()}%`;
    }
    if (this.attempted) {
      return '上传暂停 · 可断点续传';
    }
    return '待确认上传';
  }

  build() {
    Column({ space: 10 }) {
      if (this.draft === undefined) {
        Button('选择要发送的文件')
          .id('upload-choose')
          .width('100%')
          .height(40)
          .attributeModifier(pillGlass((!this.working && !this.pairingBusy && !this.restoring) ? 'primary' : 'disabled'))
          .fontColor('#FFFFFF')
          .enabled(!this.working && !this.pairingBusy && !this.restoring)
          .onClick(() => { this.chooseFile(); })
      } else {
        Row({ space: 8 }) {
          Text(this.stateBadgeLabel())
            .fontSize(11)
            .fontColor($r('app.color.brand_primary'))
            .backgroundColor($r('app.color.brand_soft_bg'))
            .padding({ left: 8, right: 8, top: 3, bottom: 3 })
            .borderRadius(4)
          Blank()
          if (!this.uploading && !this.cancelling) {
            Button('重选新文件')
              .fontSize(12)
              .height(28)
              .attributeModifier(pillGlass((!this.working && !this.pairingBusy && !this.restoring) ? 'secondary' : 'disabled'))
              .fontColor($r('app.color.btn_secondary_text'))
              .enabled(!this.working && !this.pairingBusy && !this.restoring)
              .onClick(() => { this.chooseFile(); })
          }
        }
        .width('100%')

        Text(this.draft.metadata.fileName)
          .id('upload-file-name')
          .fontSize(16)
          .fontWeight(FontWeight.Medium)
          .fontColor($r('app.color.text_primary'))

        Text(`文件大小：${formatTransferBytes(this.draft.metadata.size)}（${this.draft.metadata.size} 字节）`)
          .fontSize(13)
          .fontColor($r('app.color.text_secondary'))

        Progress({ value: this.progressPercent(), total: 100 })
          .width('100%')
          .color($r('app.color.brand_primary'))

        Text(this.offsetKnown
          ? `电脑已确认 ${formatTransferBytes(this.confirmed)} / ${formatTransferBytes(this.draft.metadata.size)}（${this.progressPercent()}%）`
          : '点击「继续上传」时将自动向电脑对账断点进度。')
          .id('upload-progress')
          .fontSize(13)
          .fontColor($r('app.color.text_secondary'))

        if (this.pendingUris.length > 0) {
          Row({ space: 8 }) {
            Text(`队列第 ${this.queueDone + 1} / ${this.queueTotal} 个（还有 ${this.pendingUris.length} 个待发）`)
              .fontSize(12)
              .fontColor($r('app.color.text_secondary'))
              .layoutWeight(1)
            if (!this.uploading && !this.cancelling) {
              Button('清空队列')
                .fontSize(11)
                .height(26)
                .attributeModifier(pillGlass('secondary'))
                .fontColor($r('app.color.btn_secondary_text'))
                .onClick(() => {
                  this.clearQueueState();
                  this.status = '已清空剩余待发队列，仅保留当前文件。';
                })
            }
          }
          .width('100%')
        }

        Row({ space: 10 }) {
          Button(this.uploading
            ? '正在上传…'
            : (this.attempted
              ? '继续上传'
              : (this.pendingUris.length > 0 ? `开始发送全部 ${this.pendingUris.length + 1} 个文件` : '开始发送到电脑')))
            .id('upload-send')
            .layoutWeight(1)
            .height(38)
            .attributeModifier(pillGlass((!this.working && !this.pairingBusy) ? 'primary' : 'disabled'))
            .fontColor('#FFFFFF')
            .enabled(!this.working && !this.pairingBusy)
            .onClick(() => { this.startUpload(); })
          Button(this.cancelling ? '正在取消…' : '取消任务')
            .id('upload-cancel')
            .layoutWeight(1)
            .height(38)
            .attributeModifier(pillGlass(((this.uploading && !this.cancelling) || (!this.working && !this.pairingBusy && !this.restoring)) ? 'secondary' : 'disabled'))
            .fontColor($r('app.color.btn_secondary_text'))
            .enabled((this.uploading && !this.cancelling) || (!this.working && !this.pairingBusy && !this.restoring))
            .onClick(() => { this.discardUpload(); })
        }
        .width('100%')

        if (this.attempted && !this.uploading) {
          Button('重新选择原文件核验续传')
            .id('upload-reselect')
            .width('100%')
            .height(36)
            .attributeModifier(pillGlass((!this.working && !this.pairingBusy) ? 'secondary' : 'disabled'))
            .fontColor($r('app.color.btn_secondary_text'))
            .enabled(!this.working && !this.pairingBusy)
            .onClick(() => { this.chooseFile(this.draft); })
        }
      }
      if (this.status.length > 0) {
        Column() {
          Text(this.status)
            .id('upload-status')
            .fontSize(13)
            .fontColor($r('app.color.text_primary'))
        }
        .width('100%')
        .alignItems(HorizontalAlign.Start)
        .padding(12)
        .borderRadius(8)
        .backgroundColor($r('app.color.card_subtle_bg'))
      }
    }
    .width('100%')
    .alignItems(HorizontalAlign.Start)
  }
}
