import { util } from '@kit.ArkTS';
import { asset } from '@kit.AssetStoreKit';
import { BusinessError } from '@kit.BasicServicesKit';
import { fileIo } from '@kit.CoreFileKit';
import { isWindowsEndpoint, PairingCredential, PairingPreview, parsePairingCredential } from './PairingCode';

export interface StoredPairing extends PairingPreview {
  deviceId: string;
  credential: string;
  privateKey?: string;
}

export interface SavedPairingSummary extends PairingPreview {
  deviceId: string;
}

interface CompactSecret {
  deviceId: string;
  credential: string;
  privateKey?: string;
}

const defaultAliasText = 'lan-file-transfer-windows-pairing-v1';
const deviceAliasPrefix = 'lan-file-transfer-win-dev-';
const pairingMetaDirName = 'pairing-meta';
const maxAssetSecretBytes = 1024;

let pairingFilesDir: string = '';
const previewCache: Map<string, PairingPreview> = new Map<string, PairingPreview>();

export function setPairingFilesDir(dir: string): void {
  if (dir.length > 0) {
    pairingFilesDir = dir;
  }
}

function encodeAlias(aliasText: string): Uint8Array {
  return new util.TextEncoder().encodeInto(aliasText);
}

function deviceAliasText(deviceId: string): string {
  return deviceAliasPrefix + deviceId;
}

function metaDirectory(): string {
  return `${pairingFilesDir}/${pairingMetaDirName}`;
}

function metaFilePath(aliasName: string): string {
  return `${metaDirectory()}/${aliasName}.json`;
}

function ensureMetaDirectory(): void {
  const dir = metaDirectory();
  if (fileIo.accessSync(dir)) {
    return;
  }
  try {
    fileIo.mkdirSync(dir, true);
  } catch (_) {
    if (!fileIo.accessSync(dir)) {
      throw new Error('Could not create pairing metadata directory');
    }
  }
}

function writeMetaFile(aliasName: string, target: PairingPreview): void {
  if (pairingFilesDir.length === 0) {
    return;
  }
  ensureMetaDirectory();
  const preview: PairingPreview = {
    address: target.address,
    port: target.port,
    caDer: target.caDer,
    pin: target.pin
  };
  const content = JSON.stringify(preview);
  const file: fileIo.File = fileIo.openSync(metaFilePath(aliasName),
    fileIo.OpenMode.CREATE | fileIo.OpenMode.READ_WRITE | fileIo.OpenMode.TRUNC);
  try {
    fileIo.writeSync(file.fd, content);
  } finally {
    fileIo.closeSync(file);
  }
}

function readMetaFile(aliasName: string): PairingPreview | undefined {
  if (pairingFilesDir.length === 0) {
    return undefined;
  }
  const path = metaFilePath(aliasName);
  if (!fileIo.accessSync(path)) {
    return undefined;
  }
  const stat: fileIo.Stat = fileIo.statSync(path);
  const buffer = new ArrayBuffer(stat.size);
  let readLength = 0;
  const file: fileIo.File = fileIo.openSync(path, fileIo.OpenMode.READ_ONLY);
  try {
    readLength = fileIo.readSync(file.fd, buffer);
  } finally {
    fileIo.closeSync(file);
  }
  const text = new util.TextDecoder('utf-8').decodeToString(new Uint8Array(buffer, 0, readLength));
  try {
    const record = JSON.parse(text) as PairingPreview | null;
    if (record === null || typeof record.address !== 'string' || typeof record.port !== 'string' ||
      !isWindowsEndpoint(record.address, record.port) || typeof record.caDer !== 'string' ||
      typeof record.pin !== 'string') {
      return undefined;
    }
    return { address: record.address, port: record.port, caDer: record.caDer, pin: record.pin };
  } catch (_) {
    return undefined;
  }
}

function removeMetaFile(aliasName: string): void {
  if (pairingFilesDir.length === 0) {
    return;
  }
  const path = metaFilePath(aliasName);
  if (!fileIo.accessSync(path)) {
    return;
  }
  try {
    fileIo.unlinkSync(path);
  } catch (_) {
    return;
  }
}

function parseInlinePreview(text: string): PairingPreview | undefined {
  try {
    const record = JSON.parse(text) as PairingPreview | null;
    if (record === null || typeof record.address !== 'string' || typeof record.port !== 'string' ||
      !isWindowsEndpoint(record.address, record.port) || typeof record.caDer !== 'string' ||
      typeof record.pin !== 'string') {
      return undefined;
    }
    return { address: record.address, port: record.port, caDer: record.caDer, pin: record.pin };
  } catch (_) {
    return undefined;
  }
}

function encodeCompact(device: PairingCredential): Uint8Array {
  const compact: CompactSecret = {
    deviceId: device.deviceId,
    credential: device.credential,
    privateKey: device.privateKey
  };
  return new util.TextEncoder().encodeInto(JSON.stringify(compact));
}

function encodeFull(target: PairingPreview, device: PairingCredential): Uint8Array {
  const record: StoredPairing = {
    address: target.address,
    port: target.port,
    caDer: target.caDer,
    pin: target.pin,
    deviceId: device.deviceId,
    credential: device.credential,
    privateKey: device.privateKey
  };
  return new util.TextEncoder().encodeInto(JSON.stringify(record));
}

function encodeSecret(target: PairingPreview, device: PairingCredential): Uint8Array {
  if (pairingFilesDir.length > 0) {
    return encodeCompact(device);
  }
  const full = encodeFull(target, device);
  return full.length <= maxAssetSecretBytes ? full : encodeCompact(device);
}

async function writePairingAsset(alias: Uint8Array, secret: Uint8Array): Promise<void> {
  try {
    if (secret.length > maxAssetSecretBytes) {
      throw new Error('Pairing exceeds the asset size limit');
    }
    const attributes: asset.AssetMap = new Map<asset.Tag, asset.Value>();
    attributes.set(asset.Tag.ALIAS, alias);
    attributes.set(asset.Tag.SECRET, secret);
    attributes.set(asset.Tag.ACCESSIBILITY, asset.Accessibility.DEVICE_UNLOCKED);
    attributes.set(asset.Tag.SYNC_TYPE, asset.SyncType.NEVER);
    attributes.set(asset.Tag.CONFLICT_RESOLUTION, asset.ConflictResolution.OVERWRITE);
    await asset.add(attributes);
  } catch (_) {
    throw new Error('Could not save pairing asset');
  }
}

function resolvePreview(aliasName: string, text: string): PairingPreview | undefined {
  const inline = parseInlinePreview(text);
  if (inline !== undefined) {
    previewCache.set(aliasName, inline);
    return inline;
  }
  const cached = previewCache.get(aliasName);
  if (cached !== undefined) {
    return cached;
  }
  const meta = readMetaFile(aliasName);
  if (meta !== undefined) {
    previewCache.set(aliasName, meta);
  }
  return meta;
}

async function readPairingAssetByName(aliasName: string): Promise<StoredPairing | undefined> {
  const query: asset.AssetMap = new Map<asset.Tag, asset.Value>();
  query.set(asset.Tag.ALIAS, encodeAlias(aliasName));
  query.set(asset.Tag.RETURN_TYPE, asset.ReturnType.ALL);
  let results: asset.AssetMap[];
  try {
    results = await asset.query(query);
  } catch (error) {
    if ((error as BusinessError).code === asset.ErrorCode.NOT_FOUND) {
      return undefined;
    }
    throw new Error('Could not read pairing asset');
  }
  const secret = results[0]?.get(asset.Tag.SECRET);
  if (!(secret instanceof Uint8Array)) {
    throw new Error('Invalid pairing asset');
  }
  try {
    const text = new util.TextDecoder('utf-8').decodeToString(secret);
    const device = parsePairingCredential(text);
    if (device === undefined) {
      throw new Error('Invalid pairing asset');
    }
    const preview = resolvePreview(aliasName, text);
    if (preview === undefined) {
      throw new Error('Invalid pairing asset');
    }
    return {
      address: preview.address,
      port: preview.port,
      caDer: preview.caDer,
      pin: preview.pin,
      deviceId: device.deviceId,
      credential: device.credential,
      privateKey: device.privateKey
    };
  } finally {
    secret.fill(0);
  }
}

async function removePairingAsset(alias: Uint8Array): Promise<void> {
  const query: asset.AssetMap = new Map<asset.Tag, asset.Value>();
  query.set(asset.Tag.ALIAS, alias);
  try {
    await asset.remove(query);
  } catch (error) {
    if ((error as BusinessError).code === asset.ErrorCode.NOT_FOUND) {
      return;
    }
    throw new Error('Could not remove pairing asset');
  }
}

async function saveRecord(aliasName: string, target: PairingPreview, device: PairingCredential): Promise<void> {
  const preview: PairingPreview = {
    address: target.address,
    port: target.port,
    caDer: target.caDer,
    pin: target.pin
  };
  const secret = encodeSecret(target, device);
  try {
    if (secret.length > maxAssetSecretBytes) {
      throw new Error('Pairing exceeds the asset size limit');
    }
    if (pairingFilesDir.length > 0) {
      writeMetaFile(aliasName, preview);
    }
    await writePairingAsset(encodeAlias(aliasName), secret);
    previewCache.set(aliasName, preview);
  } finally {
    secret.fill(0);
  }
}

export function canSavePairing(target: PairingPreview): boolean {
  return isWindowsEndpoint(target.address, target.port) && target.caDer.length > 0 &&
    target.caDer.length <= 7000 && target.pin.length === 44;
}

export async function savePairing(target: PairingPreview, device: PairingCredential): Promise<void> {
  await saveRecord(defaultAliasText, target, device);
  await saveRecord(deviceAliasText(device.deviceId), target, device);
}

export async function savePairingForDevice(target: PairingPreview, device: PairingCredential,
  setAsDefault: boolean = true): Promise<void> {
  await saveRecord(deviceAliasText(device.deviceId), target, device);
  if (setAsDefault) {
    await saveRecord(defaultAliasText, target, device);
  }
}

export async function loadStoredPairing(): Promise<StoredPairing | undefined> {
  return await readPairingAssetByName(defaultAliasText);
}

export async function loadStoredPairingByDevice(deviceId: string): Promise<StoredPairing | undefined> {
  const stored = await readPairingAssetByName(deviceAliasText(deviceId));
  if (stored !== undefined) {
    return stored;
  }
  const fallback = await readPairingAssetByName(defaultAliasText);
  return fallback !== undefined && fallback.deviceId === deviceId ? fallback : undefined;
}

export async function activateDefaultPairingByDevice(deviceId: string): Promise<boolean> {
  const stored = await loadStoredPairingByDevice(deviceId);
  if (stored === undefined) {
    return false;
  }
  const credential: PairingCredential = {
    deviceId: stored.deviceId,
    credential: stored.credential,
    privateKey: stored.privateKey
  };
  await saveRecord(defaultAliasText, stored, credential);
  return true;
}

export async function removeStoredPairingByDevice(deviceId: string): Promise<void> {
  const deviceName = deviceAliasText(deviceId);
  await removePairingAsset(encodeAlias(deviceName));
  removeMetaFile(deviceName);
  previewCache.delete(deviceName);
  const current = await loadStoredPairing();
  if (current !== undefined && current.deviceId === deviceId) {
    await removePairingAsset(encodeAlias(defaultAliasText));
    removeMetaFile(defaultAliasText);
    previewCache.delete(defaultAliasText);
  }
}

export async function loadPairingSummary(): Promise<SavedPairingSummary | undefined> {
  const record = await loadStoredPairing();
  if (record === undefined) {
    return undefined;
  }
  return { address: record.address, port: record.port, caDer: record.caDer, pin: record.pin, deviceId: record.deviceId };
}
