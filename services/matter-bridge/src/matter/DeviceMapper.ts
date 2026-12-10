import type { Endpoint, EndpointType } from "@matter/main";

import type {
  CanonicalCapabilityStateValue,
  CapabilityAvailabilityDescriptor,
  DeviceCommandValue,
  DeviceType,
  MatterBridgeExposeDevice,
} from "../protocol/index.js";
import type { AppliedAttribute } from "../bridge/CommandTranslator.js";
import type { MemberRef } from "./identifiers.js";

export interface EndpointPlan {
  readonly type: EndpointType;
  readonly member: MemberRef;
  readonly defaults?: Record<string, unknown>;
  readonly label?: string;
}

export type AttributePayload = Record<string, unknown>;

export interface StateProjection {
  readonly set: AttributePayload;
  readonly applied: readonly AppliedAttribute[];
}

export type { AppliedAttribute };

export interface CommandWiringContext {
  readonly endpoint: Endpoint;
  readonly member: MemberRef;
  readonly descriptor: CapabilityAvailabilityDescriptor;
  readonly publishOptimistic: (values: readonly DeviceCommandValue[]) => void;
  readonly publishAndAwait: (values: readonly DeviceCommandValue[]) => Promise<boolean>;
  readonly isEcho: (clusterId: string, attributeName: string, value: unknown) => boolean;
}

export interface MapperConfig {
  readonly composeLcdFallback: boolean;
}

export const DEFAULT_MAPPER_CONFIG: MapperConfig = { composeLcdFallback: false };
export const DEFAULT_MAPPER_CONTEXT: MapperContext = { config: DEFAULT_MAPPER_CONFIG };

export interface MapperContext {
  readonly config: MapperConfig;
  readonly hasWebRtcMediaPlane?: boolean;
}

export interface DeviceMapper {
  readonly deviceType: DeviceType;

  matterEndpoints(device: MatterBridgeExposeDevice, ctx?: MapperContext): readonly EndpointPlan[];

  stateToAttributes(
    member: MemberRef,
    canonicalState: Readonly<Record<string, CanonicalCapabilityStateValue | null>>,
    descriptor: CapabilityAvailabilityDescriptor,
  ): StateProjection;

  wireCommands?(ctx: CommandWiringContext): void;
}

export class DeviceMapperRegistry {
  readonly #mappers = new Map<DeviceType, DeviceMapper>();

  register(mapper: DeviceMapper): this {
    if (this.#mappers.has(mapper.deviceType)) {
      throw new Error(`A DeviceMapper for '${mapper.deviceType}' is already registered.`);
    }
    this.#mappers.set(mapper.deviceType, mapper);
    return this;
  }

  forType(deviceType: DeviceType): DeviceMapper | undefined {
    return this.#mappers.get(deviceType);
  }

  has(deviceType: DeviceType): boolean {
    return this.#mappers.has(deviceType);
  }

  registeredTypes(): readonly DeviceType[] {
    return [...this.#mappers.keys()];
  }
}

export type { CommandSink } from "../bridge/CommandSink.js";

export {
  REEVE_RAW_BEHAVIOR_KEY,
  REEVE_RAW_CLUSTER_ID,
  REEVE_RAW_ENTRIES_ATTRIBUTE_ID,
  ReeveRaw,
  ReeveRawServer,
  type ReeveRawEntry,
  rawWritePayload,
  readRawEntries,
  readRawValue,
  reeveRawDefaults,
  writeRawValue,
} from "./clusters/reeveRaw.js";
