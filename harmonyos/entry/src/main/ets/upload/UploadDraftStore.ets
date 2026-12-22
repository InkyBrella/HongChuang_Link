import { common } from '@kit.AbilityKit';
import { preferences } from '@kit.ArkData';
import { isUploadIdentifier, maxUploadSize, UploadDraft } from './UploadFile';

const preferenceName = 'hongchuang-link-upload';
const legacyDraftKey = 'active-upload-v1';

function draftKeyForDevice(deviceId: string): string {
  return 'active-upload-v2-' + deviceId;
}

function parseDraftPayload(saved: string): UploadDraft | undefined {
  if (typeof saved !== 'string' || saved === '' || saved.length > 20000) {
    return undefined;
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
    return undefined;
  }
  return draft;
}

export async function loadUploadDraft(context: common.Context, deviceId: string): Promise<UploadDraft | undefined> {
  if (!isUploadIdentifier(deviceId)) {
    return undefined;
  }
  const storage = await preferences.getPreferences(context, { name: preferenceName });
  const key = draftKeyForDevice(deviceId);
  let saved = await storage.get(key, '');
  if (saved === '') {
    // 新键为空时尝试从全局旧键平滑迁移到按设备分槽的键。
    const legacySaved = await storage.get(legacyDraftKey, '');
    if (legacySaved !== '' && typeof legacySaved === 'string') {
      let legacyDraft: UploadDraft | undefined;
      try {
        legacyDraft = parseDraftPayload(legacySaved);
      } catch (_) {
        legacyDraft = undefined;
      }
      if (legacySaved.length <= 20000 && legacyDraft !== undefined && legacyDraft.deviceId === deviceId) {
        await storage.put(key, legacySaved);
        await storage.delete(legacyDraftKey);
        await storage.flush();
        saved = legacySaved;
      }
    }
  }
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

export async function saveUploadDraft(context: common.Context, draft: UploadDraft | undefined,
  deviceId?: string): Promise<void> {
  const storage = await preferences.getPreferences(context, { name: preferenceName });
  if (draft !== undefined) {
    await storage.put(draftKeyForDevice(draft.deviceId), JSON.stringify(draft));
    const legacySaved = await storage.get(legacyDraftKey, '');
    if (legacySaved !== '' && typeof legacySaved === 'string') {
      try {
        const legacyDraft = JSON.parse(legacySaved) as UploadDraft | null;
        if (legacyDraft !== null && legacyDraft.deviceId === draft.deviceId) {
          await storage.delete(legacyDraftKey);
        }
      } catch (_) {
        // 旧键内容无法解析时保留，不影响新键写入。
      }
    }
  } else if (deviceId !== undefined && deviceId !== '') {
    await storage.delete(draftKeyForDevice(deviceId));
    const legacySaved = await storage.get(legacyDraftKey, '');
    if (legacySaved !== '' && typeof legacySaved === 'string') {
      try {
        const legacyDraft = JSON.parse(legacySaved) as UploadDraft | null;
        if (legacyDraft !== null && legacyDraft.deviceId === deviceId) {
          await storage.delete(legacyDraftKey);
        }
      } catch (_) {
        // 旧键内容无法解析时保留。
      }
    }
  } else {
    await storage.delete(legacyDraftKey);
  }
  await storage.flush();
}
