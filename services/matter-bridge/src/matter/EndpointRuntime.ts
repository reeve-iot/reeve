import type { CommandTranslator } from "../bridge/CommandTranslator.js";
import type { SceneSink } from "../bridge/SceneSink.js";
import type { SnapshotSource } from "../bridge/SnapshotSource.js";
import type { WebRtcMediaPort } from "../bridge/WebRtcMediaPort.js";
import type { RequestorSignaller } from "./RequestorSignaller.js";
import type { CapabilityAvailabilityDescriptor } from "../protocol/index.js";
import type { MemberRef } from "./identifiers.js";
import { clearClimateEndpointRuntime } from "./clusters/climateMapper.js";
import { clearApplianceReport } from "./clusters/applianceMapper.js";

export interface EndpointRuntime {
  readonly translator: CommandTranslator;
  readonly descriptor: CapabilityAvailabilityDescriptor;
  readonly member: MemberRef;
  readonly sceneSink?: SceneSink;
  readonly fabricIndex?: number;
  readonly snapshotSource?: SnapshotSource;
  readonly webRtcMediaPort?: WebRtcMediaPort;
  readonly requestorSignaller?: RequestorSignaller;
}

const registry = new Map<string, EndpointRuntime>();

export function setEndpointRuntime(endpointId: string, runtime: EndpointRuntime): void {
  registry.set(endpointId, runtime);
}

export function getEndpointRuntime(endpointId: string): EndpointRuntime | undefined {
  return registry.get(endpointId);
}

export function clearEndpointRuntime(endpointId: string): void {
  const member = registry.get(endpointId)?.member;
  if (member !== undefined) {
    clearApplianceReport(member.reeveDeviceId);
  }
  registry.delete(endpointId);
  clearClimateEndpointRuntime(endpointId);
}

export function resetEndpointRuntimes(): void {
  registry.clear();
}
