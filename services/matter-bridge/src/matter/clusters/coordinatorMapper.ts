import { BridgedNodeEndpoint } from "@matter/main/endpoints/bridged-node";

import type { CapabilityAvailabilityDescriptor, MatterBridgeExposeDevice } from "../../protocol/index.js";
import type {
  CommandWiringContext,
  DeviceMapper,
  EndpointPlan,
  StateProjection,
} from "../DeviceMapper.js";
import { ReeveRawServer, reeveRawDefaults } from "./reeveRaw.js";
import { singleRef, type MemberRef } from "../identifiers.js";
import { CanonicalStateFrame, hasCapability, readNumber, readText, StateBuilder } from "./mapperShared.js";

export const COORDINATOR_DEFAULT_ELIGIBLE = false;

const COORDINATOR_RAW_KEYS: ReadonlyArray<[string, string]> = [
  ["coordinator.firmwareVersion", "firmwareVersion"],
  ["coordinator.networkChannel", "networkChannel"],
  ["coordinator.networkAddress", "networkAddress"],
  ["coordinator.pairedDeviceCount", "pairedDeviceCount"],
];

export class CoordinatorMapper implements DeviceMapper {
  readonly deviceType = "Coordinator" as const;

  matterEndpoints(device: MatterBridgeExposeDevice): readonly EndpointPlan[] {
    const d = device.availabilityDescriptor;
    const hasAnyDiagnostic = COORDINATOR_RAW_KEYS.some(([key]) => hasCapability(d, key));
    if (!hasAnyDiagnostic) {
      return [];
    }
    const type = BridgedNodeEndpoint.with(ReeveRawServer);
    return [{ type, member: singleRef(device.logicalDeviceId), defaults: { ...reeveRawDefaults([]) } }];
  }

  stateToAttributes(
    _member: MemberRef,
    canonicalState: CanonicalStateFrame,
    descriptor: CapabilityAvailabilityDescriptor,
  ): StateProjection {
    const b = new StateBuilder();
    for (const [key, raw] of COORDINATOR_RAW_KEYS) {
      if (!hasCapability(descriptor, key)) {
        continue;
      }
      if (key === "coordinator.pairedDeviceCount") {
        const n = readNumber(canonicalState, key);
        if (n !== undefined) {
          b.rawEntry(raw, String(n));
        }
      } else {
        const v = readText(canonicalState, key);
        if (v !== undefined) {
          b.rawEntry(raw, v);
        }
      }
    }
    return b.build();
  }

  wireCommands(_ctx: CommandWiringContext): void {
  }
}

export const coordinatorMapper = new CoordinatorMapper();
