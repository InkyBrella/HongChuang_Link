/**
 * @file 桌面万能服务卡片（Form Kit）数据同步服务。
 * 在 Preferences 中持久化桌面卡片 formId 与最新摘要状态（默认电脑名、在线态），
 * 供 EntryFormAbility 冷恢复及主应用上下线/配对变更时精准推送刷新（零后台轮询费电）。
 */
import { common } from '@kit.AbilityKit';
import { preferences } from '@kit.ArkData';
import { formBindingData, formProvider } from '@kit.FormKit';

const formPrefName: string = 'hongchuang-link-forms';
const keyFormIds: string = 'active-form-ids';
const keyComputerName: string = 'card-computer-name';
const keyIsOnline: string = 'card-is-online';
const keyHasPairing: string = 'card-has-pairing';
const keyKeepAliveEnabled: string = 'card-keep-alive-enabled';
const keyNeedsRepairing: string = 'card-needs-repairing';

export interface WidgetCardState {
  hasPairing: boolean;
  computerName: string;
  isOnline: boolean;
  statusLabel: string;
  needsRepairing?: boolean;
}

export function buildCardBindingData(state: WidgetCardState): formBindingData.FormBindingData {
  const payload: Record<string, Object> = {
    'hasPairing': state.hasPairing,
    'computerName': state.computerName.length > 0 ? state.computerName : '鸿窗互联',
    'isOnline': state.isOnline,
    'statusLabel': state.statusLabel,
    'needsRepairing': state.needsRepairing === true
  };
  return formBindingData.createFormBindingData(payload);
}

function makeStatusLabel(
  hasPairing: boolean,
  isOnline: boolean,
  keepAliveEnabled: boolean,
  needsRepairing: boolean
): string {
  if (!hasPairing) {
    return '尚未配对电脑';
  }
  if (needsRepairing) {
    return '需重新配对';
  }
  if (isOnline) {
    return '已连接';
  }
  return keepAliveEnabled ? '未连接' : '已配对 · 点按连接';
}

export async function registerActiveFormId(context: common.Context, formId: string): Promise<void> {
  if (formId.length === 0) {
    return;
  }
  try {
    const store = await preferences.getPreferences(context, formPrefName);
    const raw = await store.get(keyFormIds, '[]');
    const parsed: string[] = typeof raw === 'string' ? (JSON.parse(raw) as string[]) : [];
    const list: string[] = Array.isArray(parsed) ? parsed : [];
    if (list.indexOf(formId) < 0) {
      list.push(formId);
      await store.put(keyFormIds, JSON.stringify(list));
      await store.flush();
    }
  } catch (_) {
  }
}

export async function unregisterActiveFormId(context: common.Context, formId: string): Promise<void> {
  if (formId.length === 0) {
    return;
  }
  try {
    const store = await preferences.getPreferences(context, formPrefName);
    const raw = await store.get(keyFormIds, '[]');
    const parsed: string[] = typeof raw === 'string' ? (JSON.parse(raw) as string[]) : [];
    if (!Array.isArray(parsed)) {
      return;
    }
    const next = parsed.filter((item: string) => item !== formId);
    await store.put(keyFormIds, JSON.stringify(next));
    await store.flush();
  } catch (_) {
  }
}

export async function loadSavedWidgetCardState(context: common.Context): Promise<WidgetCardState> {
  try {
    const store = await preferences.getPreferences(context, formPrefName);
    const hasPairing = (await store.get(keyHasPairing, false)) === true;
    const rawName = await store.get(keyComputerName, '');
    const computerName = typeof rawName === 'string' ? rawName : '';
    const isOnline = (await store.get(keyIsOnline, false)) === true;
    const keepAliveEnabled = (await store.get(keyKeepAliveEnabled, false)) === true;
    const needsRepairing = (await store.get(keyNeedsRepairing, false)) === true;
    const safeRepairing = hasPairing && needsRepairing;
    const safeOnline = hasPairing && !safeRepairing && isOnline;
    return {
      hasPairing: hasPairing,
      computerName: hasPairing ? (computerName.length > 0 ? computerName : 'Windows 电脑') : '鸿窗互联',
      isOnline: safeOnline,
      needsRepairing: safeRepairing,
      statusLabel: makeStatusLabel(hasPairing, safeOnline, keepAliveEnabled, safeRepairing)
    };
  } catch (_) {
    return {
      hasPairing: false,
      computerName: '鸿窗互联',
      isOnline: false,
      needsRepairing: false,
      statusLabel: '尚未配对电脑'
    };
  }
}

let lastPushedSignature: string = '';

/** 保存最新默认电脑状态并主动刷新桌面所有已添加的「鸿窗互联」卡片。 */
export async function syncWidgetCards(
  context: common.Context,
  hasPairing: boolean,
  computerName: string,
  isOnline: boolean,
  keepAliveEnabled: boolean = false,
  needsRepairing: boolean = false
): Promise<void> {
  const safeName = hasPairing ? (computerName.length > 0 ? computerName : 'Windows 电脑') : '鸿窗互联';
  const safeRepairing = hasPairing && needsRepairing;
  const safeOnline = hasPairing && !safeRepairing && isOnline;
  const sig = `${hasPairing ? '1' : '0'}|${safeOnline ? '1' : '0'}|${keepAliveEnabled ? '1' : '0'}|${safeRepairing ? '1' : '0'}|${safeName}`;
  if (sig === lastPushedSignature) {
    return;
  }
  lastPushedSignature = sig;
  const state: WidgetCardState = {
    hasPairing: hasPairing,
    computerName: safeName,
    isOnline: safeOnline,
    needsRepairing: safeRepairing,
    statusLabel: makeStatusLabel(hasPairing, safeOnline, keepAliveEnabled, safeRepairing)
  };
  try {
    const store = await preferences.getPreferences(context, formPrefName);
    await store.put(keyHasPairing, hasPairing);
    await store.put(keyComputerName, safeName);
    await store.put(keyIsOnline, safeOnline);
    await store.put(keyKeepAliveEnabled, keepAliveEnabled);
    await store.put(keyNeedsRepairing, safeRepairing);
    const raw = await store.get(keyFormIds, '[]');
    await store.flush();
    const parsed: string[] = typeof raw === 'string' ? (JSON.parse(raw) as string[]) : [];
    if (!Array.isArray(parsed) || parsed.length === 0) {
      return;
    }
    const data = buildCardBindingData(state);
    for (let i = 0; i < parsed.length; i++) {
      const formId = parsed[i];
      if (typeof formId === 'string' && formId.length > 0) {
        formProvider.updateForm(formId, data).catch(() => {
        });
      }
    }
  } catch (_) {
  }
}
