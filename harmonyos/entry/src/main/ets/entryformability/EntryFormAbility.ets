/**
 * @file 鸿窗互联桌面万能服务卡片生命周期管理（FormExtensionAbility）。
 */
import { Want } from '@kit.AbilityKit';
import { formBindingData, FormExtensionAbility, formInfo, formProvider } from '@kit.FormKit';
import {
  buildCardBindingData,
  loadSavedWidgetCardState,
  registerActiveFormId,
  unregisterActiveFormId
} from '../services/FormSyncService';

export default class EntryFormAbility extends FormExtensionAbility {
  onAddForm(want: Want): formBindingData.FormBindingData {
    const formIdValue = want.parameters !== undefined
      ? want.parameters[formInfo.FormParam.IDENTITY_KEY]
      : undefined;
    const formId = typeof formIdValue === 'string' ? formIdValue : '';
    if (formId.length > 0) {
      registerActiveFormId(this.context, formId).then(() => {
        loadSavedWidgetCardState(this.context).then((state) => {
          formProvider.updateForm(formId, buildCardBindingData(state)).catch(() => {
          });
        }).catch(() => {
        });
      }).catch(() => {
      });
    }
    return buildCardBindingData({
      hasPairing: false,
      computerName: '鸿窗互联',
      isOnline: false,
      statusLabel: '轻点打开或同步'
    });
  }

  onUpdateForm(formId: string): void {
    loadSavedWidgetCardState(this.context).then((state) => {
      formProvider.updateForm(formId, buildCardBindingData(state)).catch(() => {
      });
    }).catch(() => {
    });
  }

  onRemoveForm(formId: string): void {
    unregisterActiveFormId(this.context, formId).catch(() => {
    });
  }
}
