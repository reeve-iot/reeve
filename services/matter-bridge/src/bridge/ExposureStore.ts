import { areaTokens } from "../matter/areaTokens.js";
import type { MatterBridgeExposeDevice, MatterBridgeExposeSnapshot } from "../protocol/index.js";

export interface ExposureDocument {
  readonly lastApplied: number;
  readonly devices: Record<string, MatterBridgeExposeDevice>;
  readonly deviceTypeLists?: Record<string, readonly { deviceType: number; revision: number }[]>;
}

export const EMPTY_EXPOSURE_DOCUMENT: ExposureDocument = { lastApplied: 0, devices: {} };

export interface ExposurePersistence {
  load(): Promise<ExposureDocument | undefined>;
  save(doc: ExposureDocument): Promise<void>;
}

export interface ReconcileResult {
  readonly toAdd: readonly MatterBridgeExposeDevice[];
  readonly toRemove: readonly string[];
  readonly applied: boolean;
}

export class InMemoryExposurePersistence implements ExposurePersistence {
  #doc: ExposureDocument | undefined;
  constructor(initial?: ExposureDocument) {
    this.#doc = initial;
  }
  async load(): Promise<ExposureDocument | undefined> {
    return this.#doc;
  }
  async save(doc: ExposureDocument): Promise<void> {
    this.#doc = doc;
  }
  get current(): ExposureDocument | undefined {
    return this.#doc;
  }
}

const BUTTON_MARKER_KEY = /^(buttonCount|button\d+)$/;

function structuralUnmappedValues(device: MatterBridgeExposeDevice): Record<string, string | null> | null {
  const props = device.unmappedProperties ?? [];
  if (props.length === 0) {
    return null;
  }
  const keep =
    device.deviceType === "Unknown"
      ? props
      : device.deviceType === "SceneController"
        ? props.filter((p) => BUTTON_MARKER_KEY.test(p.key))
        : [];
  if (keep.length === 0) {
    return null;
  }
  const values: Record<string, string | null> = {};
  for (const p of keep) {
    values[p.key] = p.currentValue ?? null;
  }
  return values;
}

function offeredAreaLabels(device: MatterBridgeExposeDevice): [string, string][] | null {
  const offered = new Set(areaTokens(device.availabilityDescriptor));
  const entries = Object.entries(device.areaLabels ?? {}).filter(([token]) => offered.has(token));
  return entries.length === 0 ? null : entries.sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0));
}

function deviceFingerprint(device: MatterBridgeExposeDevice): string {
  return JSON.stringify({
    deviceType: device.deviceType,
    friendlyName: device.friendlyName,
    descriptor: device.availabilityDescriptor,
    roomName: device.roomName ?? null,
    onOffKind: device.onOffKind ?? null,
    areaLabels: offeredAreaLabels(device),
    unmapped:
      device.unmappedProperties?.map((p) => ({
        key: p.key,
        valueType: p.valueType,
        writable: p.writable ?? null,
        unit: p.unit ?? null,
        allowedValues: p.allowedValues ?? null,
      })) ?? null,
    unmappedValues: structuralUnmappedValues(device),
  });
}

function withReachabilityOf(shape: MatterBridgeExposeDevice, device: MatterBridgeExposeDevice): MatterBridgeExposeDevice {
  const { silent: _stale, ...kept } = shape;
  return { ...kept, availability: device.availability, ...(device.silent !== undefined ? { silent: device.silent } : {}) };
}

function keepsShapeWhileOffline(existing: MatterBridgeExposeDevice | undefined, device: MatterBridgeExposeDevice): existing is MatterBridgeExposeDevice {
  return existing !== undefined && device.availability === "Offline";
}

export class ExposureStore {
  readonly #persistence: ExposurePersistence;
  #doc: ExposureDocument = EMPTY_EXPOSURE_DOCUMENT;
  #persistedContent = exposureContent(EMPTY_EXPOSURE_DOCUMENT.devices);
  #saveQueue: Promise<void> = Promise.resolve();
  #saveNeeded = false;
  #loaded = false;

  constructor(persistence: ExposurePersistence) {
    this.#persistence = persistence;
  }

  async load(): Promise<ExposureDocument> {
    const persisted = (await this.#persistence.load()) ?? EMPTY_EXPOSURE_DOCUMENT;
    this.#doc = { lastApplied: 0, devices: persisted.devices, ...(persisted.deviceTypeLists ? { deviceTypeLists: persisted.deviceTypeLists } : {}) };
    this.#persistedContent = exposureContent(persisted.devices);
    this.#loaded = true;
    return this.#doc;
  }

  get lastApplied(): number {
    return this.#doc.lastApplied;
  }

  get devices(): readonly MatterBridgeExposeDevice[] {
    return Object.values(this.#doc.devices);
  }

  get(logicalDeviceId: string): MatterBridgeExposeDevice | undefined {
    return this.#doc.devices[logicalDeviceId];
  }

  deviceTypeList(endpointId: string): readonly { deviceType: number; revision: number }[] | undefined {
    return this.#doc.deviceTypeLists?.[endpointId];
  }

  async recordDeviceTypeList(endpointId: string, list: readonly { deviceType: number; revision: number }[]): Promise<void> {
    if (JSON.stringify(this.#doc.deviceTypeLists?.[endpointId]) === JSON.stringify(list) && !this.#saveNeeded) return;
    const deviceTypeLists = { ...this.#doc.deviceTypeLists, [endpointId]: list };
    this.#doc = { ...this.#doc, deviceTypeLists };
    await this.#saveLatest();
  }

  async forgetDeviceTypeList(endpointId: string): Promise<void> {
    if (!(endpointId in (this.#doc.deviceTypeLists ?? {}))) return;
    const deviceTypeLists = { ...this.#doc.deviceTypeLists };
    delete deviceTypeLists[endpointId];
    this.#doc = { ...this.#doc, deviceTypeLists };
    await this.#saveLatest();
  }

  async applySnapshot(snapshot: MatterBridgeExposeSnapshot): Promise<ReconcileResult> {
    this.#assertLoaded();

    const prev = this.#doc.devices;
    const next: Record<string, MatterBridgeExposeDevice> = {};
    const toAdd: MatterBridgeExposeDevice[] = [];

    for (const device of snapshot.devices) {
      const existing = prev[device.logicalDeviceId];
      if (keepsShapeWhileOffline(existing, device)) {
        next[device.logicalDeviceId] = withReachabilityOf(existing, device);
        continue;
      }
      next[device.logicalDeviceId] = device;
      if (existing === undefined || deviceFingerprint(existing) !== deviceFingerprint(device)) {
        toAdd.push(device);
      }
    }

    const toRemove: string[] = [];
    for (const id of Object.keys(prev)) {
      if (!(id in next)) {
        toRemove.push(id);
      }
    }

    await this.#commit({ lastApplied: snapshot.revision, devices: next });
    return { toAdd, toRemove, applied: true };
  }

  async applyAdd(device: MatterBridgeExposeDevice): Promise<{ rebuilt: boolean }> {
    this.#assertLoaded();
    const existing = this.#doc.devices[device.logicalDeviceId];
    const keep = keepsShapeWhileOffline(existing, device);
    const rebuilt = !keep && (existing === undefined || deviceFingerprint(existing) !== deviceFingerprint(device));
    const devices = { ...this.#doc.devices, [device.logicalDeviceId]: keep ? withReachabilityOf(existing, device) : device };
    await this.#commit({ lastApplied: this.#doc.lastApplied, devices });
    return { rebuilt };
  }

  async applyRemove(logicalDeviceId: string): Promise<{ removed: boolean }> {
    this.#assertLoaded();
    if (!(logicalDeviceId in this.#doc.devices)) {
      return { removed: false };
    }
    const devices = { ...this.#doc.devices };
    delete devices[logicalDeviceId];
    await this.#commit({ lastApplied: this.#doc.lastApplied, devices });
    return { removed: true };
  }

  async #commit(doc: ExposureDocument): Promise<void> {
    const deviceTypeLists = doc.deviceTypeLists ?? this.#doc.deviceTypeLists;
    if (deviceTypeLists !== undefined) doc = { ...doc, deviceTypeLists };
    const content = exposureContent(doc.devices);
    const changed = this.#persistedContent !== content;
    this.#doc = doc;
    if (changed || this.#saveNeeded) await this.#saveLatest();
  }

  #saveLatest(): Promise<void> {
    this.#saveNeeded = true;
    const save = this.#saveQueue.then(async () => {
      const latest = this.#doc;
      try {
        await this.#persistence.save(latest);
        this.#persistedContent = exposureContent(latest.devices);
        if (this.#doc === latest) this.#saveNeeded = false;
      } catch (error) {
        console.error("Could not persist Matter bridge exposure document; will retry on the next update.", error);
      }
    });
    this.#saveQueue = save;
    return save;
  }

  #assertLoaded(): void {
    if (!this.#loaded) {
      throw new Error("ExposureStore.load() must be called before applying snapshots/deltas.");
    }
  }
}

function exposureContent(devices: Record<string, MatterBridgeExposeDevice>): string {
  const sortKeys = (value: unknown): unknown => {
    if (Array.isArray(value)) return value.map(sortKeys);
    if (value !== null && typeof value === "object") {
      return Object.fromEntries(
        Object.entries(value)
          .sort(([left], [right]) => left.localeCompare(right))
          .map(([key, item]) => [key, sortKeys(item)]),
      );
    }
    return value;
  };
  const structural = Object.fromEntries(Object.entries(devices).map(([id, device]) => [id, deviceFingerprint(device)]));
  return JSON.stringify(sortKeys(structural));
}
