import { common } from '@kit.AbilityKit';
import { preferences } from '@kit.ArkData';
import { isUploadIdentifier, maxUploadSize, UploadDraft } from './UploadFile';

const preferenceName = 'lan-file-transfer-upload';
const draftKey = 'active-upload-v1';

export async function loadUploadDraft(context: common.Context, deviceId: string): Promise<UploadDraft | undefined> {
  const storage = await preferences.getPreferences(context, { name: preferenceName });
  const saved = await storage.get(draftKey, '');
  if (saved === '') {
    return undefined;
  }
  if (typeof saved !== 'string' || saved.length > 20000) {
    throw new Error('Invalid upload draft preference');
  }
  const draft = JSON.parse(saved) as UploadDraft | null;
  if (draft === null || !isUploadIdentifier(draft.deviceId) || typeof draft.uri !== 'string' ||
    !draft.uri || !Number.isFinite(draft.modifiedAt) || typeof draft.createAttempted !== 'boolean' ||
    (draft.uploadId !== '' && (!isUploadIdentifier(draft.uploadId) || !draft.createAttempted)) ||
    !draft.metadata || !isUploadIdentifier(draft.metadata.requestId) || typeof draft.metadata.fileName !== 'string' ||
    !draft.metadata.fileName || !Number.isSafeInteger(draft.metadata.size) || draft.metadata.size < 0 ||
    draft.metadata.size > maxUploadSize || typeof draft.metadata.sha256 !== 'string' ||
    !/^[a-f0-9]{64}$/.test(draft.metadata.sha256) ||
    (draft.sampleSha256 !== undefined &&
      (typeof draft.sampleSha256 !== 'string' || !/^[a-f0-9]{64}$/.test(draft.sampleSha256)))) {
    throw new Error('Invalid upload draft preference');
  }
  return draft.deviceId === deviceId ? draft : undefined;
}

export async function saveUploadDraft(context: common.Context, draft: UploadDraft | undefined): Promise<void> {
  const storage = await preferences.getPreferences(context, { name: preferenceName });
  if (draft === undefined) {
    await storage.delete(draftKey);
  } else {
    await storage.put(draftKey, JSON.stringify(draft));
  }
  await storage.flush();
}
