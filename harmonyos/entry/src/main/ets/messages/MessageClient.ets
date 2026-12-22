/**
 * @file 手机与电脑之间的双向文本/链接消息客户端。
 * 职责：
 * 1. 通过配对通道直连发送文本/链接消息，失败时写入首选项离线待发队列；
 * 2. 维护已收电脑消息列表；
 * 3. 维护每台电脑的离线事件补拉游标与事件去重表。
 */
import { common } from '@kit.AbilityKit';
import { preferences } from '@kit.ArkData';
import { cryptoFramework } from '@kit.CryptoArchitectureKit';
import { http } from '@kit.NetworkKit';
import { util } from '@kit.ArkTS';
import { StoredPairing, loadStoredPairingByDevice } from '../pairing/PairingAsset';
import { loadPairedComputerRecords, PairedComputerRecord } from '../discovery/DeviceSettingsStore';
import { PairedResponse, pairedTransferRequest } from '../pairing/PairingConnection';

/** 消息首选项存储名称。 */
const messagePrefName: string = 'hongchuang-link-messages';

/** 离线待发队列键名。 */
const pendingOutboundKey: string = 'pending-outbound-v1';

/** 已收电脑消息列表键名。 */
const inboundMessagesKey: string = 'inbound-messages-v1';

/** 本机已发送到电脑的消息历史键名。 */
const sentOutboundMessagesKey: string = 'sent-outbound-v1';

/** 单条消息内容的 UTF-8 字节数协议上限。 */
export const maxMessageUtf8Bytes: number = 65536;

/** 离线待发队列最大保留条数。 */
const maxPendingOutbound: number = 50;

/** 已收电脑消息列表最大保留条数。 */
const maxRetainedInbound: number = 50;

/** 本机已发送消息历史最大保留条数。 */
const maxRetainedSent: number = 50;

/** 每台电脑最多记录的近期事件 ID 数量。 */
const maxRecentEventIds: number = 64;

/** 消息内容类型。 */
export type MessageContentKind = 'text' | 'link';

/** 离线待发消息条目。 */
export interface OutboundMessageItem {
  /** 请求幂等标识。 */
  requestId: string;
  /** 目标电脑设备 ID。 */
  deviceId: string;
  /** 内容类型。 */
  kind: MessageContentKind;
  /** 消息标题。 */
  title: string;
  /** 消息正文。 */
  content: string;
  /** 创建时间戳（毫秒）。 */
  createdAtMs: number;
}

/** 已收到的电脑消息。 */
export interface InboundComputerMessage {
  /** 消息唯一标识。 */
  messageId: string;
  /** 来源电脑设备 ID。 */
  deviceId: string;
  /** 来源电脑名称。 */
  deviceName: string;
  /** 内容类型。 */
  kind: MessageContentKind;
  /** 消息标题。 */
  title: string;
  /** 消息正文。 */
  content: string;
  /** 创建时间戳（毫秒）。 */
  createdAtMs: number;
  /** 服务端事件序号。 */
  seq: number;
}

/** 本机已成功发送至电脑的消息记录。 */
export interface SentComputerMessage {
  /** 消息唯一标识（或请求 ID）。 */
  messageId: string;
  /** 目标电脑设备 ID。 */
  deviceId: string;
  /** 目标电脑名称。 */
  deviceName: string;
  /** 内容类型。 */
  kind: MessageContentKind;
  /** 消息标题。 */
  title: string;
  /** 消息正文。 */
  content: string;
  /** 发送时间戳（毫秒）。 */
  createdAtMs: number;
}

/** 发送消息的结果。 */
export interface SendMessageOutcome {
  /** 发送结果状态。 */
  status: 'sent' | 'queued' | 'failed';
  /** 电脑分配的消息 ID（仅发送成功时有效）。 */
  messageId: string;
  /** 是否为电脑端判定的重复消息。 */
  duplicate: boolean;
  /** 当前离线待发队列剩余条数。 */
  queuedCount: number;
  /** 面向用户展示的状态说明。 */
  statusMessage: string;
}

/** 已收消息监听器。 */
export type InboundMessageListener = (msg: InboundComputerMessage, isRealtime: boolean) => void;

/** 待发队列变化监听器。 */
export type MessageQueueListener = () => void;

/** 待发队列原始载荷（持久化 JSON 结构）。 */
interface OutboundMessagePayload {
  requestId: string;
  deviceId: string;
  kind: string;
  title: string;
  content: string;
  createdAtMs: number;
}

/** 已收消息原始载荷（持久化 JSON 结构）。 */
interface InboundMessagePayload {
  messageId: string;
  deviceId: string;
  deviceName: string;
  kind: string;
  title: string;
  content: string;
  createdAtMs: number;
  seq: number;
}

/** 已发消息原始载荷（持久化 JSON 结构）。 */
interface SentMessagePayload {
  messageId: string;
  deviceId: string;
  deviceName: string;
  kind: string;
  title: string;
  content: string;
  createdAtMs: number;
}

/** 消息发送请求体。 */
interface OutboundMessageRequestBody {
  requestId: string;
  kind: MessageContentKind;
  title: string;
  content: string;
  createdAtMs: number;
}

/** 电脑对发送消息的确认载荷。 */
interface MessageAcceptedPayload {
  messageId?: string;
  duplicate?: boolean;
}

/** 已收消息监听器列表。 */
const inboundListeners: InboundMessageListener[] = [];

/** 待发队列变化监听器列表。 */
const queueListeners: MessageQueueListener[] = [];

/** 正在冲刷待发队列的设备集合，用于防止并发重入。 */
const flushingDevices: Set<string> = new Set<string>();

/** 消息首选项缓存实例。 */
let cachedMessageStore: preferences.Preferences | undefined = undefined;

function serverEpochKey(deviceId: string): string {
  return 'server-epoch-' + deviceId;
}

/** 消息存储串行链，保证读-改-写操作互斥执行。 */
let messageStoreChain: Promise<void> = Promise.resolve();

/**
 * 以串行方式独占执行消息存储相关操作，避免并发读写造成数据丢失。
 *
 * @param work 需要互斥执行的异步工作
 * @returns 工作函数的返回值
 */
async function runMessageStoreExclusive<T>(work: () => Promise<T>): Promise<T> {
  const previous: Promise<void> = messageStoreChain;
  let release: () => void = (): void => {};
  messageStoreChain = new Promise<void>((resolve: () => void) => {
    release = resolve;
  });
  await previous;
  try {
    return await work();
  } finally {
    release();
  }
}

/**
 * 按请求 ID 原子移除单条待发项，读-改-写全程持有串行锁。
 *
 * @param context 应用上下文
 * @param requestId 请求标识
 * @returns 移除后队列剩余条数
 */
async function removePendingByRequestId(context: common.Context, requestId: string): Promise<number> {
  let changed: boolean = false;
  const remaining: number = await runMessageStoreExclusive<number>(async (): Promise<number> => {
    const queue: OutboundMessageItem[] = await readPendingQueue(context);
    const kept: OutboundMessageItem[] = [];
    for (let i = 0; i < queue.length; i++) {
      if (queue[i].requestId === requestId) {
        changed = true;
      } else {
        kept.push(queue[i]);
      }
    }
    if (changed) {
      await writePendingQueue(context, kept);
    }
    return kept.length;
  });
  if (changed) {
    notifyQueueChanged();
  }
  return remaining;
}

/**
 * 在监听器列表中查找指定监听器的下标。
 *
 * @param listeners 监听器列表
 * @param target 目标监听器
 * @returns 下标（未找到返回 -1）
 */
function queueIndexOfListener<T>(listeners: T[], target: T): number {
  for (let i = 0; i < listeners.length; i++) {
    if (listeners[i] === target) {
      return i;
    }
  }
  return -1;
}

function lastSeqKey(deviceId: string): string {
  return 'last-seq-' + deviceId;
}

function seenEventIdsKey(deviceId: string): string {
  return 'seen-eids-' + deviceId;
}

/**
 * 获取（并缓存）消息首选项存储实例。
 *
 * @param context 应用上下文
 * @returns 首选项存储实例
 */
async function getMessageStore(context: common.Context): Promise<preferences.Preferences> {
  if (cachedMessageStore === undefined) {
    cachedMessageStore = await preferences.getPreferences(context, messagePrefName);
  }
  return cachedMessageStore;
}

/**
 * 通知所有已收消息监听器。
 *
 * @param msg 新收到的电脑消息
 */
function notifyInboundListeners(msg: InboundComputerMessage, isRealtime: boolean): void {
  for (let i = 0; i < inboundListeners.length; i++) {
    try {
      inboundListeners[i](msg, isRealtime);
    } catch (_) {
    }
  }
}

/** 通知所有待发队列变化监听器。 */
function notifyQueueChanged(): void {
  for (let i = 0; i < queueListeners.length; i++) {
    try {
      queueListeners[i]();
    } catch (_) {
    }
  }
}

/**
 * 从持久化文本中解析离线待发队列。
 *
 * @param text 首选项中的 JSON 文本
 * @returns 解析并校验后的待发队列
 */
function parsePendingOutboundItems(text: string): OutboundMessageItem[] {
  const result: OutboundMessageItem[] = [];
  let parsed: OutboundMessagePayload[] | null = null;
  try {
    parsed = JSON.parse(text) as OutboundMessagePayload[] | null;
  } catch (_) {
    return result;
  }
  if (parsed === null || !Array.isArray(parsed)) {
    return result;
  }
  for (let i = 0; i < parsed.length; i++) {
    const record = parsed[i];
    if (record === null || typeof record.requestId !== 'string' || record.requestId.length === 0 ||
      typeof record.deviceId !== 'string' || record.deviceId.length === 0 ||
      (record.kind !== 'text' && record.kind !== 'link') ||
      typeof record.title !== 'string' || typeof record.content !== 'string' ||
      typeof record.createdAtMs !== 'number') {
      continue;
    }
    const item: OutboundMessageItem = {
      requestId: record.requestId,
      deviceId: record.deviceId,
      kind: record.kind === 'link' ? 'link' : 'text',
      title: record.title,
      content: record.content,
      createdAtMs: record.createdAtMs
    };
    result.push(item);
  }
  return result;
}

/**
 * 从持久化文本中解析已收电脑消息列表。
 *
 * @param text 首选项中的 JSON 文本
 * @returns 解析并校验后的已收消息列表
 */
function parseInboundItems(text: string): InboundComputerMessage[] {
  const result: InboundComputerMessage[] = [];
  let parsed: InboundMessagePayload[] | null = null;
  try {
    parsed = JSON.parse(text) as InboundMessagePayload[] | null;
  } catch (_) {
    return result;
  }
  if (parsed === null || !Array.isArray(parsed)) {
    return result;
  }
  for (let i = 0; i < parsed.length; i++) {
    const record = parsed[i];
    if (record === null || typeof record.messageId !== 'string' || record.messageId.length === 0 ||
      typeof record.deviceId !== 'string' || record.deviceId.length === 0 ||
      typeof record.deviceName !== 'string' ||
      (record.kind !== 'text' && record.kind !== 'link') ||
      typeof record.title !== 'string' || typeof record.content !== 'string' ||
      typeof record.createdAtMs !== 'number' || typeof record.seq !== 'number') {
      continue;
    }
    const item: InboundComputerMessage = {
      messageId: record.messageId,
      deviceId: record.deviceId,
      deviceName: record.deviceName,
      kind: record.kind === 'link' ? 'link' : 'text',
      title: record.title,
      content: record.content,
      createdAtMs: record.createdAtMs,
      seq: record.seq
    };
    result.push(item);
  }
  return result;
}

function parseSentItems(text: string): SentComputerMessage[] {
  const result: SentComputerMessage[] = [];
  let parsed: SentMessagePayload[] | null = null;
  try {
    parsed = JSON.parse(text) as SentMessagePayload[] | null;
  } catch (_) {
    return result;
  }
  if (parsed === null || !Array.isArray(parsed)) {
    return result;
  }
  for (let i = 0; i < parsed.length; i++) {
    const record = parsed[i];
    if (record === null || typeof record.messageId !== 'string' || record.messageId.length === 0 ||
      typeof record.deviceId !== 'string' ||
      typeof record.deviceName !== 'string' ||
      (record.kind !== 'text' && record.kind !== 'link') ||
      typeof record.title !== 'string' || typeof record.content !== 'string' ||
      typeof record.createdAtMs !== 'number') {
      continue;
    }
    result.push({
      messageId: record.messageId,
      deviceId: record.deviceId,
      deviceName: record.deviceName.length > 0 ? record.deviceName : 'Windows 电脑',
      kind: record.kind === 'link' ? 'link' : 'text',
      title: record.title,
      content: record.content,
      createdAtMs: record.createdAtMs
    });
  }
  return result;
}

async function resolveComputerDisplayName(context: common.Context, deviceId: string): Promise<string> {
  if (deviceId.length > 0) {
    try {
      const records: PairedComputerRecord[] = await loadPairedComputerRecords(context);
      for (let i = 0; i < records.length; i++) {
        if (records[i].deviceId === deviceId && records[i].deviceName.length > 0) {
          return records[i].deviceName;
        }
      }
    } catch (_) {
    }
  }
  return 'Windows 电脑';
}

async function readSentMessages(context: common.Context): Promise<SentComputerMessage[]> {
  const store = await getMessageStore(context);
  const raw = await store.get(sentOutboundMessagesKey, '[]');
  const text = typeof raw === 'string' ? raw : '[]';
  return parseSentItems(text);
}

async function recordSentMessageInternal(
  context: common.Context,
  messageId: string,
  deviceId: string,
  kind: MessageContentKind,
  title: string,
  content: string,
  createdAtMs: number
): Promise<void> {
  const peerName = await resolveComputerDisplayName(context, deviceId);
  const effectiveId = messageId.length > 0 ? messageId : ('sent-' + String(createdAtMs));
  await runMessageStoreExclusive(async (): Promise<void> => {
    const items = await readSentMessages(context);
    for (let i = 0; i < items.length; i++) {
      if (items[i].messageId === effectiveId) {
        return;
      }
    }
    items.unshift({
      messageId: effectiveId,
      deviceId: deviceId,
      deviceName: peerName,
      kind: kind,
      title: title,
      content: content,
      createdAtMs: createdAtMs
    });
    while (items.length > maxRetainedSent) {
      items.pop();
    }
    const store = await getMessageStore(context);
    await store.put(sentOutboundMessagesKey, JSON.stringify(items));
    await store.flush();
  });
}

/**
 * 从持久化文本中解析事件 ID 字符串数组。
 *
 * @param text 首选项中的 JSON 文本
 * @returns 解析并校验后的事件 ID 列表
 */
function parseEventIdArray(text: string): string[] {
  const result: string[] = [];
  let parsed: string[] | null = null;
  try {
    parsed = JSON.parse(text) as string[] | null;
  } catch (_) {
    return result;
  }
  if (parsed === null || !Array.isArray(parsed)) {
    return result;
  }
  for (let i = 0; i < parsed.length; i++) {
    const element = parsed[i];
    if (typeof element === 'string' && element.length > 0) {
      result.push(element);
    }
  }
  return result;
}

/**
 * 读取离线待发队列。
 *
 * @param context 应用上下文
 * @returns 当前待发队列
 */
async function readPendingQueue(context: common.Context): Promise<OutboundMessageItem[]> {
  const store = await getMessageStore(context);
  const raw = await store.get(pendingOutboundKey, '[]');
  const text = typeof raw === 'string' ? raw : '[]';
  return parsePendingOutboundItems(text);
}

/**
 * 写回离线待发队列并落盘。
 *
 * @param context 应用上下文
 * @param queue 待写入的队列
 */
async function writePendingQueue(context: common.Context, queue: OutboundMessageItem[]): Promise<void> {
  const store = await getMessageStore(context);
  await store.put(pendingOutboundKey, JSON.stringify(queue));
  await store.flush();
}

/**
 * 读取已收电脑消息列表。
 *
 * @param context 应用上下文
 * @returns 已收消息列表（最新在前）
 */
async function readInboundMessages(context: common.Context): Promise<InboundComputerMessage[]> {
  const store = await getMessageStore(context);
  const raw = await store.get(inboundMessagesKey, '[]');
  const text = typeof raw === 'string' ? raw : '[]';
  return parseInboundItems(text);
}

/**
 * 将消息按 requestId 幂等写入离线待发队列（满 50 条时淘汰最旧项）。
 *
 * @param context 应用上下文
 * @param deviceId 目标电脑设备 ID
 * @param requestId 请求幂等标识
 * @param kind 内容类型
 * @param title 消息标题
 * @param content 消息正文
 * @param createdAtMs 创建时间戳（毫秒）
 * @returns 入队后的发送结果
 */
async function enqueueOutboundItem(context: common.Context, deviceId: string, requestId: string,
  kind: MessageContentKind, title: string, content: string,
  createdAtMs: number): Promise<SendMessageOutcome> {
  const queuedCount: number = await runMessageStoreExclusive<number>(async (): Promise<number> => {
    const queue = await readPendingQueue(context);
    const kept: OutboundMessageItem[] = [];
    for (let i = 0; i < queue.length; i++) {
      if (queue[i].requestId !== requestId) {
        kept.push(queue[i]);
      }
    }
    const item: OutboundMessageItem = {
      requestId: requestId,
      deviceId: deviceId,
      kind: kind,
      title: title,
      content: content,
      createdAtMs: createdAtMs
    };
    kept.push(item);
    while (kept.length > maxPendingOutbound) {
      kept.shift();
    }
    await writePendingQueue(context, kept);
    return kept.length;
  });
  notifyQueueChanged();
  const outcome: SendMessageOutcome = {
    status: 'queued',
    messageId: '',
    duplicate: false,
    queuedCount: queuedCount,
    statusMessage: '当前无法直连电脑，已加入离线待发队列（待发 ' + String(queuedCount) +
      ' 条），恢复连接后将自动送达。'
  };
  return outcome;
}

/**
 * 订阅新收到的电脑消息。
 *
 * @param cb 消息监听器
 */
export function subscribeInboundMessages(cb: InboundMessageListener): void {
  if (queueIndexOfListener(inboundListeners, cb) < 0) {
    inboundListeners.push(cb);
  }
}

/**
 * 退订已收电脑消息监听。
 *
 * @param cb 消息监听器
 */
export function unsubscribeInboundMessages(cb: InboundMessageListener): void {
  const index = queueIndexOfListener(inboundListeners, cb);
  if (index >= 0) {
    inboundListeners.splice(index, 1);
  }
}

/**
 * 订阅待发队列变化。
 *
 * @param cb 队列变化监听器
 */
export function subscribeMessageQueueChanged(cb: MessageQueueListener): void {
  if (queueIndexOfListener(queueListeners, cb) < 0) {
    queueListeners.push(cb);
  }
}

/**
 * 退订待发队列变化监听。
 *
 * @param cb 队列变化监听器
 */
export function unsubscribeMessageQueueChanged(cb: MessageQueueListener): void {
  const index = queueIndexOfListener(queueListeners, cb);
  if (index >= 0) {
    queueListeners.splice(index, 1);
  }
}

/**
 * 判断文本内容是普通文本还是链接。
 *
 * @param content 待判定的文本
 * @returns 内容类型
 */
export function classifyTextOrLink(content: string): MessageContentKind {
  const trimmed = content.trim();
  if (trimmed.length > 8 && !/\s/.test(trimmed) &&
    (trimmed.startsWith('http://') || trimmed.startsWith('https://'))) {
    return 'link';
  }
  return 'text';
}

/**
 * 计算文本的 UTF-8 字节数。
 *
 * @param content 待测量的文本
 * @returns UTF-8 字节数
 */
export function utf8ByteLength(content: string): number {
  return new util.TextEncoder().encodeInto(content).byteLength;
}

/**
 * 生成 32 位小写十六进制的随机请求标识。
 *
 * @returns 请求标识
 */
export function generateRequestIdHex(): string {
  const blob: cryptoFramework.DataBlob = cryptoFramework.createRandom().generateRandomSync(16);
  let hex = '';
  for (let i = 0; i < blob.data.length; i++) {
    const value = blob.data[i];
    hex += value < 16 ? '0' + value.toString(16) : value.toString(16);
  }
  return hex;
}

/**
 * 发送文本/链接消息：直连成功立即送达；确定性失败返回错误；
 * 瞬态失败按 requestId 幂等写入离线待发队列等待重连补发。
 *
 * @param context 应用上下文
 * @param pairing 当前配对信息
 * @param rawContent 原始正文
 * @param rawTitle 原始标题（可选）
 * @param existingRequestId 复用既有请求标识（可选，用于重发）
 * @returns 发送结果
 */
export async function sendOrQueueMessage(context: common.Context, pairing: StoredPairing, rawContent: string,
  rawTitle: string = '', existingRequestId: string = ''): Promise<SendMessageOutcome> {
  if (rawContent.trim().length === 0) {
    const emptyOutcome: SendMessageOutcome = {
      status: 'failed',
      messageId: '',
      duplicate: false,
      queuedCount: 0,
      statusMessage: '草稿为空，请先粘贴或输入要发送的文本。'
    };
    return emptyOutcome;
  }
  const bytes = utf8ByteLength(rawContent);
  if (bytes > maxMessageUtf8Bytes) {
    const oversizedOutcome: SendMessageOutcome = {
      status: 'failed',
      messageId: '',
      duplicate: false,
      queuedCount: 0,
      statusMessage: '文本超过 64 KiB 协议上限，请改用文件发送。'
    };
    return oversizedOutcome;
  }
  const kind = classifyTextOrLink(rawContent);
  const trimmedTitle = rawTitle.trim();
  const title = trimmedTitle.length > 0 ? trimmedTitle.substring(0, 120) :
    (kind === 'link' ? '链接分享' : '文本消息');
  const requestId = existingRequestId.length > 0 ? existingRequestId : generateRequestIdHex();
  const createdAtMs = Date.now();
  const body: OutboundMessageRequestBody = {
    requestId: requestId,
    kind: kind,
    title: title,
    content: rawContent,
    createdAtMs: createdAtMs
  };
  let response: PairedResponse;
  try {
    response = await pairedTransferRequest(pairing, http.RequestMethod.POST, '/v1/messages',
      JSON.stringify(body), 8000, 0);
  } catch (_) {
    return await enqueueOutboundItem(context, pairing.deviceId, requestId, kind, title, rawContent,
      createdAtMs);
  }
  if (response.responseCode === 200 || response.responseCode === 201) {
    let messageId = '';
    let duplicate = false;
    if (typeof response.result === 'string') {
      try {
        const payload = JSON.parse(response.result) as MessageAcceptedPayload | null;
        if (payload !== null && typeof payload.messageId === 'string') {
          messageId = payload.messageId;
        }
        if (payload !== null && payload.duplicate === true) {
          duplicate = true;
        }
      } catch (_) {
      }
    }
    const remainingCount: number = await removePendingByRequestId(context, requestId);
    await recordSentMessageInternal(
      context,
      messageId.length > 0 ? messageId : requestId,
      pairing.deviceId,
      kind,
      title,
      rawContent,
      createdAtMs
    ).catch((): void => {});
    notifyQueueChanged();
    flushPendingMessages(context, pairing.deviceId).catch((): void => {
    });
    const sentOutcome: SendMessageOutcome = {
      status: 'sent',
      messageId: messageId,
      duplicate: duplicate,
      queuedCount: remainingCount,
      statusMessage: '已发送到电脑收件箱。'
    };
    return sentOutcome;
  }
  if (response.responseCode === 400 || response.responseCode === 401 || response.responseCode === 403 ||
    response.responseCode === 409 || response.responseCode === 413) {
    let statusMessage = '电脑拒绝了该消息请求，请检查内容后重试。';
    if (response.responseCode === 401 || response.responseCode === 403) {
      statusMessage = '设备凭证已失效，请重新配对后再发送。';
    } else if (response.responseCode === 413) {
      statusMessage = '文本超过 64 KiB 协议上限，请改用文件发送。';
    }
    const failedOutcome: SendMessageOutcome = {
      status: 'failed',
      messageId: '',
      duplicate: false,
      queuedCount: 0,
      statusMessage: statusMessage
    };
    return failedOutcome;
  }
  return await enqueueOutboundItem(context, pairing.deviceId, requestId, kind, title, rawContent,
    createdAtMs);
}

/**
 * 冲刷指定电脑的离线待发队列：按顺序逐条重发。
 * 2xx 计入送达并移除；400/409/413 属确定性失败直接移除；
 * 401/403 或网络错误停止本轮冲刷，保留剩余待发项。
 *
 * @param context 应用上下文
 * @param deviceId 目标电脑设备 ID
 * @returns 本轮送达条数
 */
export async function flushPendingMessages(context: common.Context, deviceId: string): Promise<number> {
  if (flushingDevices.has(deviceId)) {
    return 0;
  }
  flushingDevices.add(deviceId);
  try {
    const queue = await readPendingQueue(context);
    const targets: OutboundMessageItem[] = [];
    for (let i = 0; i < queue.length; i++) {
      if (queue[i].deviceId === deviceId) {
        targets.push(queue[i]);
      }
    }
    if (targets.length === 0) {
      return 0;
    }
    const pairing: StoredPairing | undefined = await loadStoredPairingByDevice(deviceId);
    if (pairing === undefined) {
      return 0;
    }
    let deliveredCount = 0;
    for (let i = 0; i < targets.length; i++) {
      const item = targets[i];
      const body: OutboundMessageRequestBody = {
        requestId: item.requestId,
        kind: item.kind,
        title: item.title,
        content: item.content,
        createdAtMs: item.createdAtMs
      };
      let response: PairedResponse;
      try {
        response = await pairedTransferRequest(pairing, http.RequestMethod.POST, '/v1/messages',
          JSON.stringify(body), 8000, 0);
      } catch (_) {
        break;
      }
      if (response.responseCode === 200 || response.responseCode === 201) {
        await removePendingByRequestId(context, item.requestId);
        await recordSentMessageInternal(
          context,
          item.requestId,
          item.deviceId,
          item.kind,
          item.title,
          item.content,
          item.createdAtMs
        ).catch((): void => {});
        deliveredCount += 1;
        continue;
      }
      if (response.responseCode === 400 || response.responseCode === 409 || response.responseCode === 413) {
        await removePendingByRequestId(context, item.requestId);
        continue;
      }
      break;
    }
    return deliveredCount;
  } finally {
    flushingDevices.delete(deviceId);
  }
}

/**
 * 读取离线待发队列。
 *
 * @param context 应用上下文
 * @param deviceId 可选，仅读取指定电脑的待发项
 * @returns 待发消息列表
 */
export async function loadPendingMessages(context: common.Context,
  deviceId: string = ''): Promise<OutboundMessageItem[]> {
  const queue = await readPendingQueue(context);
  if (deviceId.length === 0) {
    return queue;
  }
  const matched: OutboundMessageItem[] = [];
  for (let i = 0; i < queue.length; i++) {
    if (queue[i].deviceId === deviceId) {
      matched.push(queue[i]);
    }
  }
  return matched;
}

/**
 * 清空全部或指定电脑的离线待发队列。
 *
 * @param context 应用上下文
 * @param deviceId 可选，仅清空指定电脑的待发项
 */
export async function clearPendingMessages(context: common.Context, deviceId: string = ''): Promise<void> {
  if (deviceId.length === 0) {
    await runMessageStoreExclusive(async (): Promise<void> => {
      await writePendingQueue(context, []);
    });
    notifyQueueChanged();
    return;
  }
  await runMessageStoreExclusive(async (): Promise<void> => {
    const queue = await readPendingQueue(context);
    const kept: OutboundMessageItem[] = [];
    for (let i = 0; i < queue.length; i++) {
      if (queue[i].deviceId !== deviceId) {
        kept.push(queue[i]);
      }
    }
    await writePendingQueue(context, kept);
  });
  notifyQueueChanged();
}

/**
 * 记录一条来自电脑的消息（按 messageId 去重，最新在前，最多保留 50 条）。
 *
 * @param context 应用上下文
 * @param msg 收到的电脑消息
 * @returns 是否为新消息（重复消息返回 false）
 */
export async function recordInboundComputerMessage(context: common.Context,
  msg: InboundComputerMessage, isRealtime: boolean = false): Promise<boolean> {
  const isNew: boolean = await runMessageStoreExclusive<boolean>(async (): Promise<boolean> => {
    const messages = await readInboundMessages(context);
    for (let i = 0; i < messages.length; i++) {
      if (messages[i].messageId === msg.messageId) {
        return false;
      }
    }
    messages.unshift(msg);
    while (messages.length > maxRetainedInbound) {
      messages.pop();
    }
    const store = await getMessageStore(context);
    await store.put(inboundMessagesKey, JSON.stringify(messages));
    await store.flush();
    return true;
  });
  if (isNew) {
    notifyInboundListeners(msg, isRealtime);
    notifyQueueChanged();
  }
  return isNew;
}

/**
 * 读取已收电脑消息列表（最新在前）。
 *
 * @param context 应用上下文
 * @returns 已收消息列表
 */
export async function loadInboundComputerMessages(
  context: common.Context): Promise<InboundComputerMessage[]> {
  return await readInboundMessages(context);
}

/**
 * 清空已收电脑消息列表。
 *
 * @param context 应用上下文
 */
export async function clearInboundComputerMessages(context: common.Context): Promise<void> {
  await runMessageStoreExclusive(async (): Promise<void> => {
    const store = await getMessageStore(context);
    await store.put(inboundMessagesKey, '[]');
    await store.flush();
  });
  notifyQueueChanged();
}

/**
 * 读取本机已发送至电脑的消息历史列表（最新在前）。
 */
export async function loadSentComputerMessages(context: common.Context): Promise<SentComputerMessage[]> {
  return await readSentMessages(context);
}

/**
 * 清空本机已发送至电脑的消息历史列表。
 */
export async function clearSentComputerMessages(context: common.Context): Promise<void> {
  await runMessageStoreExclusive(async (): Promise<void> => {
    const store = await getMessageStore(context);
    await store.put(sentOutboundMessagesKey, '[]');
    await store.flush();
  });
  notifyQueueChanged();
}

/**
 * 读取指定电脑的离线事件补拉游标。
 *
 * @param context 应用上下文
 * @param deviceId 电脑设备 ID
 * @returns 已同步的最大事件序号（默认 0）
 */
export async function loadLastEventSeq(context: common.Context, deviceId: string): Promise<number> {
  const store = await getMessageStore(context);
  const raw = await store.get(lastSeqKey(deviceId), 0);
  return typeof raw === 'number' ? raw : 0;
}

/**
 * 保存指定电脑的离线事件补拉游标（仅当游标前进时更新）。
 *
 * @param context 应用上下文
 * @param deviceId 电脑设备 ID
 * @param seq 最新事件序号
 */
export async function saveLastEventSeq(context: common.Context, deviceId: string,
  seq: number): Promise<void> {
  await runMessageStoreExclusive(async (): Promise<void> => {
    const store = await getMessageStore(context);
    const raw = await store.get(lastSeqKey(deviceId), 0);
    const current = typeof raw === 'number' ? raw : 0;
    if (seq <= current) {
      return;
    }
    await store.put(lastSeqKey(deviceId), seq);
    await store.flush();
  });
}

/**
 * 标记事件 ID 已见（每台电脑最多保留 64 个近期事件 ID）。
 *
 * @param context 应用上下文
 * @param deviceId 电脑设备 ID
 * @param eventId 事件 ID
 * @returns 是否首次出现（重复事件返回 false 表示应跳过）
 */
export async function tryMarkEventIdSeen(context: common.Context, deviceId: string,
  eventId: string): Promise<boolean> {
  return await runMessageStoreExclusive<boolean>(async (): Promise<boolean> => {
    const store = await getMessageStore(context);
    const key = seenEventIdsKey(deviceId);
    const raw = await store.get(key, '[]');
    const text = typeof raw === 'string' ? raw : '[]';
    const seen = parseEventIdArray(text);
    if (seen.indexOf(eventId) >= 0) {
      return false;
    }
    seen.push(eventId);
    while (seen.length > maxRecentEventIds) {
      seen.shift();
    }
    await store.put(key, JSON.stringify(seen));
    await store.flush();
    return true;
  });
}

/**
 * 仅重置入站事件游标与已见事件表，保留用户离线待发消息队列不丢失，
 * 用于被动失配或远端撤销通知等不应清空待发队列的场景。
 *
 * @param context 应用上下文
 * @param deviceId 电脑设备 ID
 */
export async function resetDeviceEventCursorOnly(context: common.Context, deviceId: string): Promise<void> {
  await runMessageStoreExclusive(async (): Promise<void> => {
    const store = await getMessageStore(context);
    await store.delete(lastSeqKey(deviceId));
    await store.delete(seenEventIdsKey(deviceId));
    await store.delete(serverEpochKey(deviceId));
    await store.flush();
  });
}

/**
 * 重置指定电脑的事件同步状态：删除补拉游标与事件去重表，
 * 并清空该电脑的离线待发队列（用于删除配对或重新配对）。
 *
 * @param context 应用上下文
 * @param deviceId 电脑设备 ID
 */
export async function resetDeviceEventSync(context: common.Context, deviceId: string): Promise<void> {
  await runMessageStoreExclusive(async (): Promise<void> => {
    const store = await getMessageStore(context);
    await store.delete(lastSeqKey(deviceId));
    await store.delete(seenEventIdsKey(deviceId));
    await store.delete(serverEpochKey(deviceId));
    const queue = await readPendingQueue(context);
    const kept: OutboundMessageItem[] = [];
    for (let i = 0; i < queue.length; i++) {
      if (queue[i].deviceId !== deviceId) {
        kept.push(queue[i]);
      }
    }
    await writePendingQueue(context, kept);
  });
  notifyQueueChanged();
}

/**
 * 只读查询指定事件 ID 是否已被标记为已见。
 *
 * @param context 应用上下文
 * @param deviceId 电脑设备 ID
 * @param eventId 事件 ID
 * @returns 是否已见（true 表示重复事件）
 */
export async function hasEventIdSeen(context: common.Context, deviceId: string,
  eventId: string): Promise<boolean> {
  const store = await getMessageStore(context);
  const raw = await store.get(seenEventIdsKey(deviceId), '[]');
  const text = typeof raw === 'string' ? raw : '[]';
  const seen = parseEventIdArray(text);
  return seen.indexOf(eventId) >= 0;
}

/**
 * 幂等标记事件 ID 为已见（在串行锁内执行，超限淘汰最旧项）。
 *
 * @param context 应用上下文
 * @param deviceId 电脑设备 ID
 * @param eventId 事件 ID
 */
export async function markEventIdSeen(context: common.Context, deviceId: string,
  eventId: string): Promise<void> {
  await runMessageStoreExclusive(async (): Promise<void> => {
    const store = await getMessageStore(context);
    const key = seenEventIdsKey(deviceId);
    const raw = await store.get(key, '[]');
    const text = typeof raw === 'string' ? raw : '[]';
    const seen = parseEventIdArray(text);
    if (seen.indexOf(eventId) < 0) {
      seen.push(eventId);
      while (seen.length > maxRecentEventIds) {
        seen.shift();
      }
      await store.put(key, JSON.stringify(seen));
    }
    await store.flush();
  });
}

/**
 * 同步服务端纪元：纪元变化时重置补拉游标与事件去重表。
 *
 * @param context 应用上下文
 * @param deviceId 电脑设备 ID
 * @param serverEpoch 服务端纪元
 * @returns 纪元是否发生变化（true 表示已触发游标重置）
 */
export async function syncServerEpoch(context: common.Context, deviceId: string,
  serverEpoch: string): Promise<boolean> {
  const trimmed = serverEpoch.trim();
  if (trimmed.length === 0) {
    return false;
  }
  return await runMessageStoreExclusive<boolean>(async (): Promise<boolean> => {
    const store = await getMessageStore(context);
    const raw = await store.get(serverEpochKey(deviceId), '');
    const stored = typeof raw === 'string' ? raw : '';
    if (stored === trimmed) {
      return false;
    }
    await store.put(serverEpochKey(deviceId), trimmed);
    if (stored.length === 0) {
      const seqRaw = await store.get(lastSeqKey(deviceId), 0);
      const lastSeq = typeof seqRaw === 'number' ? seqRaw : 0;
      if (lastSeq > 0) {
        await store.put(lastSeqKey(deviceId), 0);
        await store.delete(seenEventIdsKey(deviceId));
        await store.flush();
        return true;
      }
      await store.flush();
      return false;
    }
    await store.put(lastSeqKey(deviceId), 0);
    await store.delete(seenEventIdsKey(deviceId));
    await store.flush();
    return true;
  });
}
