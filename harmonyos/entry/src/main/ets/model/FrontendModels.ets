/**
 * @file 前端领域状态模型：定义发送草稿、投屏状态与自动连接策略选项，
 * 供界面层与业务层共享使用。
 */
export type DraftKind = 'empty' | 'text' | 'link' | 'file';

/** 发送草稿模型：描述待发送内容（文本/链接/文件）的展示信息与发送状态。 */
export interface SendDraft {
  kind: DraftKind;
  title: string;
  content: string;
  sizeText: string;
  sourceLabel: string;
  sendStatus: string;
  statusMessage: string;
}

/** 投屏状态机：空闲 → 待授权 → 连接中 → 推流中 → 停止中/已停止/失败。 */
export type ScreenShareStatus = 'idle' | 'awaitingConsent' | 'connecting' | 'streaming' | 'stopping' | 'stopped' | 'failed';

/** 自动连接策略选项：mode 为策略标识，label 为界面展示文案。 */
export interface AutoConnectOption {
  mode: string;
  label: string;
}

/** 生成自动连接策略选项：从不自动连接 / 仅默认设备 / 所有已配对设备。 */
export function createAutoConnectOptions(): AutoConnectOption[] {
  return [
    { mode: 'never', label: '从不自动连接' },
    { mode: 'defaultOnly', label: '仅默认连接设备' },
    { mode: 'allPaired', label: '所有已配对设备' }
  ];
}
