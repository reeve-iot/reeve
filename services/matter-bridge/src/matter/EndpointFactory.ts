import { Endpoint, type EndpointType } from "@matter/main";
import { FixedLabelServer } from "@matter/main/behaviors/fixed-label";
import { BridgedDeviceBasicInformationServer } from "@matter/main/behaviors/bridged-device-basic-information";
import { DescriptorServer } from "@matter/main/behaviors/descriptor";

import type { CapabilityAvailabilityDescriptor, DeviceCommandValue, MatterBridgeExposeDevice } from "../protocol/index.js";
import { CommandTranslator } from "../bridge/CommandTranslator.js";
import { RepeatSuppressor } from "../bridge/repeatLog.js";
import type { CommandSink } from "../bridge/CommandSink.js";
import type { SceneSink } from "../bridge/SceneSink.js";
import type { SnapshotSource } from "../bridge/SnapshotSource.js";
import type { WebRtcMediaPort } from "../bridge/WebRtcMediaPort.js";
import type { RequestorSignaller } from "./RequestorSignaller.js";
import { closeWebRtcSessionsFor } from "./clusters/cameraWebRtc.js";
import type { ExposureStore } from "../bridge/ExposureStore.js";
import { REEVE_RAW_BEHAVIOR_KEY, type ReeveRawEntry } from "./clusters/reeveRaw.js";
import {
  type CommandWiringContext,
  DEFAULT_MAPPER_CONFIG,
  type DeviceMapperRegistry,
  type EndpointPlan,
  type MapperConfig,
  type MapperContext,
} from "./DeviceMapper.js";
import {
  clearEndpointRuntime,
  setEndpointRuntime,
} from "./EndpointRuntime.js";
import {
  endpointIdFor,
  type MemberRef,
  memberKey,
  parseEndpointId,
  serialNumberFor,
  stripDashes,
  uniqueIdFor,
} from "./identifiers.js";

function memberKeyBelongsToDevice(memberIndexKey: string, strippedGuid: string): boolean {
  return memberIndexKey === strippedGuid || memberIndexKey.startsWith(`${strippedGuid}:`);
}

export function availabilityToReachable(availability: string | undefined, silent?: boolean): boolean {
  if (availability === undefined || silent === true) {
    return false;
  }
  const v = availability.toLowerCase();
  return v === "online" || v === "available" || v === "fresh";
}

const ROOM_LABEL = "room";

function withRoomLabel(type: EndpointType): EndpointType {
  const composable = type as EndpointType & { with?(...behaviors: unknown[]): EndpointType };
  if (typeof composable.with !== "function") {
    return type;
  }
  try {
    return composable.with(FixedLabelServer);
  } catch {
    return type;
  }
}

function isBlock(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function mergeSeed(
  defaults: Record<string, unknown>,
  seed: Record<string, unknown>,
): Record<string, unknown> {
  const clusters = Object.keys(seed);
  if (clusters.length === 0) {
    return defaults;
  }
  const out: Record<string, unknown> = { ...defaults };
  for (const clusterId of clusters) {
    const block = seed[clusterId];
    const existing = out[clusterId];
    if (!isBlock(block) || !isBlock(existing)) {
      out[clusterId] = block;
      continue;
    }
    const merged: Record<string, unknown> = { ...existing, ...block };
    if (clusterId === REEVE_RAW_BEHAVIOR_KEY) {
      merged["entries"] = mergeRawEntries(existing["entries"], block["entries"]);
    }
    out[clusterId] = merged;
  }
  return out;
}

function mergeRawEntries(existing: unknown, projected: unknown): readonly ReeveRawEntry[] {
  const byKey = new Map<string, ReeveRawEntry>();
  for (const list of [existing, projected]) {
    if (!Array.isArray(list)) {
      continue;
    }
    for (const entry of list as ReeveRawEntry[]) {
      if (entry && typeof entry.key === "string") {
        byKey.set(entry.key, entry);
      }
    }
  }
  return [...byKey.values()];
}

export interface BuiltEndpoint {
  readonly endpoint: Endpoint;
  readonly member: MemberRef;
}

export interface EndpointIndexEntry {
  readonly endpoint: Endpoint;
  readonly member: MemberRef;
}

export interface EndpointFactoryOptions {
  readonly aggregator: Endpoint;
  readonly exposureStore: ExposureStore;
  readonly registry: DeviceMapperRegistry;
  readonly sink: CommandSink;
  readonly fabricIndex?: number;
  readonly sceneSink?: SceneSink;
  readonly mapperConfig?: MapperConfig;
  readonly snapshotSource?: SnapshotSource;
  readonly webRtcMediaPort?: WebRtcMediaPort;
  readonly requestorSignaller?: RequestorSignaller;
}

export class EndpointFactory {
  readonly #opts: EndpointFactoryOptions;
  readonly #byMember = new Map<string, EndpointIndexEntry>();
  readonly #reachableByMember = new Map<string, boolean>();
  readonly #byEndpointId = new Map<string, string>();
  readonly #translators = new Map<string, CommandTranslator>();
  readonly #gapReports = new RepeatSuppressor();
  readonly #withoutEndpoints = new Set<string>();

  readonly #mapperContext: MapperContext;

  constructor(opts: EndpointFactoryOptions) {
    this.#opts = opts;
    this.#mapperContext = {
      config: opts.mapperConfig ?? DEFAULT_MAPPER_CONFIG,
      hasWebRtcMediaPlane: opts.webRtcMediaPort !== undefined && opts.requestorSignaller !== undefined,
    };
  }

  get size(): number {
    return this.#byMember.size;
  }

  get devicesWithoutEndpointsCount(): number {
    return this.#withoutEndpoints.size;
  }

  get reachabilityCacheSize(): number {
    return this.#reachableByMember.size;
  }

  endpointFor(member: MemberRef): Endpoint | undefined {
    return this.#byMember.get(memberKey(member))?.endpoint;
  }

  membersForDevice(reeveDeviceId: string): Array<{ endpoint: Endpoint; member: MemberRef; translator: CommandTranslator }> {
    const guid = stripDashes(reeveDeviceId);
    const out: Array<{ endpoint: Endpoint; member: MemberRef; translator: CommandTranslator }> = [];
    for (const [key, entry] of this.#byMember) {
      if (!memberKeyBelongsToDevice(key, guid)) {
        continue;
      }
      const translator = this.#translators.get(entry.endpoint.id);
      if (translator !== undefined) {
        out.push({ endpoint: entry.endpoint, member: entry.member, translator });
      }
    }
    return out;
  }

  memberForEndpointId(endpointId: string): MemberRef | undefined {
    const key = this.#byEndpointId.get(endpointId);
    if (key === undefined) {
      return undefined;
    }
    return this.#byMember.get(key)?.member ?? parseEndpointId(endpointId);
  }

  translatorForEndpointId(endpointId: string): CommandTranslator | undefined {
    return this.#translators.get(endpointId);
  }

  async exposeDevice(device: MatterBridgeExposeDevice): Promise<BuiltEndpoint[]> {
    const mapper = this.#opts.registry.forType(device.deviceType);
    if (mapper === undefined) {
      this.#withoutEndpoints.add(device.logicalDeviceId);
      console.warn("[matter-bridge] bridge.expose_skipped_unmapped_type", {
        logicalDeviceId: device.logicalDeviceId,
        deviceType: device.deviceType,
      });
      return [];
    }
    const plans = mapper.matterEndpoints(device, this.#mapperContext);
    if (plans.length === 0) {
      this.#withoutEndpoints.add(device.logicalDeviceId);
      console.warn("[matter-bridge] bridge.expose_skipped_no_clusters", {
        logicalDeviceId: device.logicalDeviceId,
        deviceType: device.deviceType,
        detail: "the device is NOT present in Matter: no controller will see it",
      });
      return [];
    }
    this.#withoutEndpoints.delete(device.logicalDeviceId);

    const reachable = availabilityToReachable(device.availability, device.silent);
    const built: BuiltEndpoint[] = [];
    for (const plan of plans) {
      const seed =
        device.canonicalState === undefined
          ? undefined
          : mapper.stateToAttributes(plan.member, device.canonicalState, device.availabilityDescriptor).set;
      const endpoint = await this.#buildAndAttach(device, plan, reachable, seed);
      this.#index(endpoint, plan.member);
      this.#reachableByMember.set(memberKey(plan.member), reachable);

      const translator = new CommandTranslator({
        logicalDeviceId: device.logicalDeviceId,
        deviceType: device.deviceType,
        sink: this.#opts.sink,
        ...(this.#opts.fabricIndex !== undefined ? { fabricIndex: this.#opts.fabricIndex } : {}),
      });
      this.#translators.set(endpoint.id, translator);
      setEndpointRuntime(endpoint.id, {
        translator,
        descriptor: device.availabilityDescriptor,
        member: plan.member,
        ...(this.#opts.sceneSink !== undefined ? { sceneSink: this.#opts.sceneSink } : {}),
        ...(this.#opts.fabricIndex !== undefined ? { fabricIndex: this.#opts.fabricIndex } : {}),
        ...(this.#opts.snapshotSource !== undefined ? { snapshotSource: this.#opts.snapshotSource } : {}),
        ...(this.#mapperContext.hasWebRtcMediaPlane
          ? { webRtcMediaPort: this.#opts.webRtcMediaPort!, requestorSignaller: this.#opts.requestorSignaller! }
          : {}),
      });

      mapper.wireCommands?.(this.#wiringContext(endpoint, plan.member, device.availabilityDescriptor, translator));
      await this.#trackDeviceTypeList(endpoint);
      built.push({ endpoint, member: plan.member });
    }
    return built;
  }

  async #trackDeviceTypeList(endpoint: Endpoint): Promise<void> {
    const store = this.#opts.exposureStore;
    const descriptor = endpoint.stateOf(DescriptorServer) as { deviceTypeList: readonly { deviceType: number; revision: number }[] };
    const current = descriptor.deviceTypeList.map(({ deviceType, revision }) => ({ deviceType, revision }));
    const previous = store.deviceTypeList(endpoint.id);
    if (previous !== undefined && JSON.stringify(previous) !== JSON.stringify(current)) {
      try {
        await this.#increaseConfigurationVersion(endpoint);
      } catch (error) {
        console.warn("[matter-bridge] bridge.configuration_version_bump_failed", {
          endpointId: endpoint.id,
          error: error instanceof Error ? error.message : String(error),
        });
      }
    }
    await store.recordDeviceTypeList(endpoint.id, current);
  }

  async #increaseConfigurationVersion(endpoint: Endpoint): Promise<void> {
    await endpoint.act(async (agent) => {
      await agent.get(BridgedDeviceBasicInformationServer).increaseConfigurationVersion();
    });
  }

  async #buildAndAttach(
    device: MatterBridgeExposeDevice,
    plan: EndpointPlan,
    reachable: boolean,
    seed?: Record<string, unknown>,
  ): Promise<Endpoint> {
    const id = endpointIdFor(plan.member);
    const label = plan.label ?? device.friendlyName;
    const build = (defaults: Record<string, unknown>): Record<string, unknown> => ({
      id,
      ...defaults,
      bridgedDeviceBasicInformation: {
        configurationVersion: 1,
        nodeLabel: label,
        productName: label,
        productLabel: label,
        serialNumber: serialNumberFor(plan.member),
        uniqueId: uniqueIdFor(plan.member),
        vendorName: "Reeve",
        reachable,
      },
    });

    this.#reportBehaviorGap(device, plan, seed);

    const planDefaults = plan.defaults ?? {};
    const room = device.roomName?.trim();
    const enriched = seed === undefined ? planDefaults : mergeSeed(planDefaults, seed);
    const type = room ? withRoomLabel(plan.type) : plan.type;
    const defaults =
      room && type !== plan.type ? { ...enriched, fixedLabel: { labelList: [{ label: ROOM_LABEL, value: room }] } } : enriched;

    try {
      return await this.#attach(type, build(defaults));
    } catch (error) {
      if (defaults === planDefaults && type === plan.type) {
        throw error;
      }
      console.warn("[matter-bridge] bridge.endpoint_enrichment_rejected", {
        logicalDeviceId: device.logicalDeviceId,
        endpointId: id,
        error: error instanceof Error ? error.message : String(error),
      });
      return await this.#attach(plan.type, build(planDefaults));
    }
  }

  #reportBehaviorGap(
    device: MatterBridgeExposeDevice,
    plan: EndpointPlan,
    seed: Record<string, unknown> | undefined,
  ): void {
    if (seed === undefined) {
      return;
    }
    const declared = new Set(Object.keys((plan.type as unknown as { behaviors?: Record<string, unknown> }).behaviors ?? {}));
    const missing = Object.keys(seed).filter((cluster) => !declared.has(cluster));
    if (missing.length === 0) {
      return;
    }
    const endpointId = endpointIdFor(plan.member);
    const signature = `${endpointId}|${missing.join(",")}`;
    if (this.#gapReports.record(signature) === undefined) {
      return;
    }
    console.error("[matter-bridge] bridge.endpoint_behavior_gap", {
      logicalDeviceId: device.logicalDeviceId,
      deviceType: device.deviceType,
      endpointId,
      undeclaredClusters: missing,
      declaredBehaviors: [...declared].sort(),
      detail: "the mapper projects these clusters but the endpoint plan does not compose their behavior; every state frame carrying them will be dropped",
    });
  }

  async #attach(type: EndpointType, options: Record<string, unknown>): Promise<Endpoint> {
    const endpoint = new Endpoint(type as never, options as never);
    await (this.#opts.aggregator as Endpoint & { add(e: Endpoint): Promise<void> }).add(endpoint);
    return endpoint;
  }

  #wiringContext(
    endpoint: Endpoint,
    member: MemberRef,
    descriptor: CapabilityAvailabilityDescriptor,
    translator: CommandTranslator,
  ): CommandWiringContext {
    return {
      endpoint,
      member,
      descriptor,
      publishOptimistic: (values: readonly DeviceCommandValue[]) => translator.publishOptimistic(values),
      publishAndAwait: (values: readonly DeviceCommandValue[]) => translator.publishAndAwait(values),
      isEcho: (clusterId, attributeName, value) => translator.isEcho(clusterId, attributeName, value),
    };
  }

  async setReachable(reeveDeviceId: string, availability: string | undefined, silent?: boolean): Promise<void> {
    const reachable = availabilityToReachable(availability, silent);
    const guid = stripDashes(reeveDeviceId);
    for (const [key, entry] of this.#byMember) {
      if (!memberKeyBelongsToDevice(key, guid)) {
        continue;
      }
      if (this.#reachableByMember.get(key) === reachable) continue;
      await (entry.endpoint as Endpoint & { set(v: unknown): Promise<void> }).set({
        bridgedDeviceBasicInformation: { reachable },
      });
      if (this.#byMember.get(key) === entry) this.#reachableByMember.set(key, reachable);
    }
  }

  async unexposeDevice(reeveDeviceId: string, preserveStorage = false): Promise<void> {
    this.#withoutEndpoints.delete(reeveDeviceId);
    const guid = stripDashes(reeveDeviceId);
    const toClose: Endpoint[] = [];
    for (const [key, entry] of this.#byMember) {
      if (memberKeyBelongsToDevice(key, guid)) {
        toClose.push(entry.endpoint);
        this.#reachableByMember.delete(key);
      }
    }
    for (const endpoint of toClose) {
      try {
        await this.#closeEndpoint(endpoint, !preserveStorage);
      } catch (error) {
        console.warn("[matter-bridge] bridge.endpoint_close_failed", {
          endpointId: endpoint.id,
          error: error instanceof Error ? error.message : String(error),
        });
      }
    }
  }

  async #closeEndpoint(endpoint: Endpoint, remove = true): Promise<void> {
    const endpointId = endpoint.id;
    await closeWebRtcSessionsFor(endpointId);
    try {
      if (remove) {
        await this.#deleteOrClose(endpoint);
      } else {
        await endpoint.close();
      }
      if (remove) await this.#opts.exposureStore.forgetDeviceTypeList(endpointId);
    } finally {
      const key = this.#byEndpointId.get(endpointId);
      if (key !== undefined) {
        this.#byMember.delete(key);
        this.#reachableByMember.delete(key);
        this.#byEndpointId.delete(endpointId);
      }
      this.#translators.delete(endpointId);
      if (remove) {
        this.#gapReports.clearPrefix(`${endpointId}|`);
      }
      clearEndpointRuntime(endpointId);
    }
  }

  async #deleteOrClose(endpoint: Endpoint): Promise<void> {
    try {
      await endpoint.delete();
    } catch (error) {
      console.warn("[matter-bridge] bridge.endpoint_erase_failed", {
        endpointId: endpoint.id,
        error: error instanceof Error ? error.message : String(error),
      });
      await endpoint.close();
    }
  }

  #index(endpoint: Endpoint, member: MemberRef): void {
    const key = memberKey(member);
    this.#byMember.set(key, { endpoint, member });
    this.#byEndpointId.set(endpoint.id, key);
  }

  rebuildIndexFromParts(): void {
    this.#byMember.clear();
    this.#byEndpointId.clear();
    this.#reachableByMember.clear();
    for (const part of this.#opts.aggregator.parts) {
      const member = parseEndpointId(part.id);
      if (member === undefined) {
        continue;
      }
      this.#index(part, member);
    }
  }
}
