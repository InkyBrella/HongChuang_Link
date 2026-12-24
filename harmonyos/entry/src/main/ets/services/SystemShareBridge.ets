/**
 * @file 系统分享桥接：接收外部应用通过 ohos.want.action.sendData 分享的内容。
 * 解析采用双路径：优先经 ShareKit 标准化记录读取，失败时回退到标准 Want
 * 参数（uri / ability.params.stream / 各文本字段）兜底；结果分类为
 * 文本/链接/文件后分发给订阅方。
 */
import { Want } from '@kit.AbilityKit';
import { systemShare } from '@kit.ShareKit';
import { classifyTextOrLink } from '../messages/MessageClient';

/** 进入应用的分享内容载荷：已分类为文本/链接/文件。 */
export interface IncomingSharePayload {
  payloadType: 'text' | 'link' | 'file';
  title: string;
  textContent: string;
  /** 兼容字段：第一个文件 URI（无文件时为空串）。 */
  fileUri: string;
  /** 全部分享文件 URI（多图/多文件分享时为多项，单文件时与 fileUri 一致）。 */
  fileUris: string[];
}

export type IncomingShareListener = (payload: IncomingSharePayload) => void;
export type ForegroundLifecycleListener = () => void;

const SHARE_SEND_ACTION: string = 'ohos.want.action.sendData';
const PARAM_SHARE_CONTENT: string = 'shareContent';
const PARAM_TEXT: string = 'text';
const PARAM_SHARE_ABSTRACT: string = 'ohos.extra.param.key.shareAbstract';
const PARAM_STREAM: string = 'ability.params.stream';
const PARAM_TITLE: string = 'title';
const PARAM_CONTENT_TITLE: string = 'ohos.extra.param.key.contentTitle';

let pendingShare: IncomingSharePayload | undefined = undefined;
const shareListeners: IncomingShareListener[] = [];
const foregroundListeners: ForegroundLifecycleListener[] = [];
const windowFocusListeners: ForegroundLifecycleListener[] = [];

/** 订阅新的分享内容（含 Ability 存活期间经 onNewWant 进入的分享）。 */
export function subscribeIncomingShare(cb: IncomingShareListener): void {
  shareListeners.push(cb);
}

export function unsubscribeIncomingShare(cb: IncomingShareListener): void {
  const index: number = shareListeners.indexOf(cb);
  if (index >= 0) {
    shareListeners.splice(index, 1);
  }
}

/** 取出并清空待处理的分享载荷（供冷启动后首页主动消费）。 */
export function consumePendingIncomingShare(): IncomingSharePayload | undefined {
  const payload: IncomingSharePayload | undefined = pendingShare;
  pendingShare = undefined;
  return payload;
}

export function subscribeAbilityForeground(cb: ForegroundLifecycleListener): void {
  foregroundListeners.push(cb);
}

export function unsubscribeAbilityForeground(cb: ForegroundLifecycleListener): void {
  const index: number = foregroundListeners.indexOf(cb);
  if (index >= 0) {
    foregroundListeners.splice(index, 1);
  }
}

export function notifyAbilityForeground(): void {
  for (let index = 0; index < foregroundListeners.length; index++) {
    foregroundListeners[index]();
  }
}

export function subscribeWindowFocusActive(cb: ForegroundLifecycleListener): void {
  windowFocusListeners.push(cb);
}

export function unsubscribeWindowFocusActive(cb: ForegroundLifecycleListener): void {
  const index: number = windowFocusListeners.indexOf(cb);
  if (index >= 0) {
    windowFocusListeners.splice(index, 1);
  }
}

export function notifyWindowFocusActive(): void {
  for (let index = 0; index < windowFocusListeners.length; index++) {
    windowFocusListeners[index]();
  }
}

function isWebLink(uri: string): boolean {
  return uri.startsWith('http://') || uri.startsWith('https://');
}

function readStringParam(params: Record<string, Object> | undefined, key: string): string {
  if (params === undefined) {
    return '';
  }
  const value: Object | undefined = params[key];
  if (typeof value === 'string' && value.length > 0) {
    return value;
  }
  return '';
}

function appendFileUri(uris: string[], uri: string): void {
  if (uri.length > 0 && !isWebLink(uri) && uris.indexOf(uri) < 0) {
    uris.push(uri);
  }
}

function extractStreamFileUris(value: Object | undefined): string[] {
  const uris: string[] = [];
  if (value !== undefined) {
    if (typeof value === 'string') {
      appendFileUri(uris, value);
    } else if (Array.isArray(value)) {
      const items: Array<Object> = value as Array<Object>;
      for (let index = 0; index < items.length; index++) {
        const item: Object = items[index];
        if (typeof item === 'string') {
          appendFileUri(uris, item);
        }
      }
    }
  }
  return uris;
}


function buildFilePayload(title: string, uris: string[]): IncomingSharePayload {
  return {
    payloadType: 'file',
    title: title.length > 0 ? title : '系统分享文件',
    textContent: '',
    fileUri: uris.length > 0 ? uris[0] : '',
    fileUris: uris.slice()
  };
}

function buildClassifiedPayload(title: string, content: string): IncomingSharePayload | undefined {
  const trimmed: string = content.trim();
  if (trimmed.length === 0) {
    return undefined;
  }
  const kind = classifyTextOrLink(trimmed);
  const payload: IncomingSharePayload = {
    payloadType: kind === 'link' ? 'link' : 'text',
    title: title,
    textContent: trimmed,
    fileUri: '',
    fileUris: []
  };
  return payload;
}

/**
 * 解析进入的分享 Want：先走 ShareKit systemShare.getSharedData 路径提取
 * 标准化记录，未命中时再按标准 Want 参数（uri / stream / 文本字段）兜底解析；
 * 提取成功后缓存为待处理载荷并通知所有订阅者。
 */
export async function captureIncomingShareWant(want: Want): Promise<void> {
  if (want.action !== SHARE_SEND_ACTION && (want.uri === undefined || want.uri.length === 0) &&
    want.parameters === undefined) {
    return;
  }

  let extracted: IncomingSharePayload | undefined = undefined;

  try {
    const sharedData = await systemShare.getSharedData(want);
    const records = sharedData.getRecords();
    if (records.length > 0) {
      const fileUris: string[] = [];
      const textParts: string[] = [];
      let title: string = '';
      let fileTitle: string = '';
      for (let index = 0; index < records.length; index++) {
        const rec = records[index];
        const recUri: string = typeof rec.uri === 'string' ? rec.uri : '';
        const recContent: string = typeof rec.content === 'string' ? rec.content : '';
        const recTitle: string = typeof rec.title === 'string' && rec.title.length > 0 ? rec.title : '';
        if (recTitle.length > 0 && title.length === 0) {
          title = recTitle;
        }
        if (recUri.length > 0) {
          if (isWebLink(recUri)) {
            textParts.push(recUri);
          } else {
            if (fileUris.length === 0 && recTitle.length > 0) {
              fileTitle = recTitle;
            }
            appendFileUri(fileUris, recUri);
          }
        }
        if (recContent.trim().length > 0) {
          textParts.push(recContent.trim());
        }
      }
      if (fileUris.length > 0) {
        extracted = buildFilePayload(fileTitle, fileUris);
      } else {
        const classified: IncomingSharePayload | undefined =
          buildClassifiedPayload(title.length > 0 ? title : '系统分享内容', textParts.join(' '));
        if (classified !== undefined) {
          extracted = classified;
        }
      }
    }
  } catch (_) {
  }

  if (extracted === undefined && want.action === SHARE_SEND_ACTION) {
    const params: Record<string, Object> | undefined = want.parameters;
    let title: string = readStringParam(params, PARAM_TITLE);
    if (title.length === 0) {
      title = readStringParam(params, PARAM_CONTENT_TITLE);
    }

    if (typeof want.uri === 'string' && want.uri.length > 0) {
      if (isWebLink(want.uri)) {
        const linkPayload: IncomingSharePayload = {
          payloadType: 'link',
          title: title.length > 0 ? title : '系统分享链接',
          textContent: want.uri,
          fileUri: '',
          fileUris: []
        };
        extracted = linkPayload;
      } else {
        extracted = buildFilePayload(title, [want.uri]);
      }
    } else {
      const streamUris: string[] = extractStreamFileUris(params === undefined ? undefined : params[PARAM_STREAM]);
      if (streamUris.length > 0) {
        extracted = buildFilePayload(title, streamUris);
      } else {
        let textValue: string = readStringParam(params, PARAM_SHARE_CONTENT);
        if (textValue.length === 0) {
          textValue = readStringParam(params, PARAM_TEXT);
        }
        if (textValue.length === 0) {
          textValue = readStringParam(params, PARAM_SHARE_ABSTRACT);
        }
        if (textValue.trim().length > 0) {
          const classified: IncomingSharePayload | undefined =
            buildClassifiedPayload(title.length > 0 ? title : '系统分享内容', textValue);
          if (classified !== undefined) {
            extracted = classified;
          }
        }
      }
    }
  }

  if (extracted !== undefined) {
    if (shareListeners.length > 0) {
      // 热启动场景：页面监听器已就绪，直接单次投递并清空 pendingShare，防止紧随的 onForeground 重复消费。
      pendingShare = undefined;
      const snapshot: IncomingShareListener[] = shareListeners.slice();
      for (let index = 0; index < snapshot.length; index++) {
        snapshot[index](extracted);
      }
    } else {
      // 冷启动场景：页面尚未挂载监听器，暂存至 pendingShare 等待首页 aboutToAppear 主动消费一次。
      pendingShare = extracted;
    }
  }
}

export type QuickActionListener = (action: string) => void;

const PARAM_QUICK_ACTION: string = 'hcl_quick_action';
let pendingQuickAction: string | undefined = undefined;
const quickActionListeners: QuickActionListener[] = [];

export function subscribeQuickAction(cb: QuickActionListener): void {
  if (quickActionListeners.indexOf(cb) < 0) {
    quickActionListeners.push(cb);
  }
}

export function unsubscribeQuickAction(cb: QuickActionListener): void {
  const index: number = quickActionListeners.indexOf(cb);
  if (index >= 0) {
    quickActionListeners.splice(index, 1);
  }
}

export function consumePendingQuickAction(): string | undefined {
  const action = pendingQuickAction;
  pendingQuickAction = undefined;
  return action;
}

/** 拦截桌面快捷方式（shortcuts_config）与桌面万能服务卡片点击跳转动作。 */
export function captureQuickActionWant(want: Want): void {
  const params: Record<string, Object> | undefined = want.parameters;
  const rawAction = params !== undefined ? params[PARAM_QUICK_ACTION] : undefined;
  if (typeof rawAction !== 'string' || rawAction.trim().length === 0) {
    return;
  }
  const action = rawAction.trim();
  if (quickActionListeners.length > 0) {
    pendingQuickAction = undefined;
    const snapshot = quickActionListeners.slice();
    for (let i = 0; i < snapshot.length; i++) {
      snapshot[i](action);
    }
  } else {
    pendingQuickAction = action;
  }
}
