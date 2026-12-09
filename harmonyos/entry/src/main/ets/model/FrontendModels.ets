export type DraftKind = 'empty' | 'text' | 'link' | 'file';

export interface SendDraft {
  kind: DraftKind;
  title: string;
  content: string;
  sizeText: string;
  sourceLabel: string;
  sendStatus: string;
  statusMessage: string;
}

export type ScreenShareStatus = 'idle' | 'awaitingConsent' | 'connecting' | 'streaming' | 'stopping' | 'stopped' | 'failed';

export interface AutoConnectOption {
  mode: string;
  label: string;
}

export function createAutoConnectOptions(): AutoConnectOption[] {
  return [
    { mode: 'never', label: '从不自动连接' },
    { mode: 'defaultOnly', label: '仅默认设备' },
    { mode: 'allPaired', label: '所有已配对设备' }
  ];
}
