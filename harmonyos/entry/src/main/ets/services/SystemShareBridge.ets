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
  fileUri: string;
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

function extractStreamFileUri(value: Object | undefined): string {
  if (typeof value === 'string' && value.startsWith('file://')) {
    return value;
  }
  if (value !== undefined && Array.isArray(value)) {
    const items: Array<Object> = value as Array<Object>;
    if (items.length === 1) {
      const first: Object = items[0];
      if (typeof first === 'string' && first.startsWith('file://')) {
        return first;
      }
    }
  }
  return '';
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
    fileUri: ''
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
      const rec = records[0];
      const recUri: string = typeof rec.uri === 'string' ? rec.uri : '';
      const recContent: string = typeof rec.content === 'string' ? rec.content : '';
      const recTitle: string = typeof rec.title === 'string' && rec.title.length > 0 ? rec.title : '';
      if (recUri.length > 0 && !isWebLink(recUri)) {
        const filePayload: IncomingSharePayload = {
          payloadType: 'file',
          title: recTitle.length > 0 ? recTitle : '系统分享文件',
          textContent: '',
          fileUri: recUri
        };
        extracted = filePayload;
      } else {
        let combined: string = recContent;
        if (isWebLink(recUri)) {
          combined = combined.length > 0 ? combined + ' ' + recUri : recUri;
        }
        const classified: IncomingSharePayload | undefined =
          buildClassifiedPayload(recTitle.length > 0 ? recTitle : '系统分享内容', combined);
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
          fileUri: ''
        };
        extracted = linkPayload;
      } else {
        const filePayload: IncomingSharePayload = {
          payloadType: 'file',
          title: title.length > 0 ? title : '系统分享文件',
          textContent: '',
          fileUri: want.uri
        };
        extracted = filePayload;
      }
    } else {
      const streamUri: string = extractStreamFileUri(params === undefined ? undefined : params[PARAM_STREAM]);
      if (streamUri.length > 0) {
        const filePayload: IncomingSharePayload = {
          payloadType: 'file',
          title: title.length > 0 ? title : '系统分享文件',
          textContent: '',
          fileUri: streamUri
        };
        extracted = filePayload;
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
