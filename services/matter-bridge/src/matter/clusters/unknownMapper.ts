import { BridgedNodeEndpoint } from "@matter/main/endpoints/bridged-node";

import type {
  CanonicalUnmappedProperty,
  CapabilityAvailabilityDescriptor,
  MatterBridgeExposeDevice,
} from "../../protocol/index.js";
import type {
  CommandWiringContext,
  DeviceMapper,
  EndpointPlan,
  StateProjection,
} from "../DeviceMapper.js";
import { ReeveRawServer, reeveRawDefaults } from "./reeveRaw.js";
import { singleRef, type MemberRef } from "../identifiers.js";
import { CanonicalStateFrame, StateBuilder } from "./mapperShared.js";
import { isSceneDevice, sceneActivatorPlan } from "./sceneActivator.js";

function rawEntriesFromUnmapped(props: readonly CanonicalUnmappedProperty[]): Array<{ key: string; value: string }> {
  const entries: Array<{ key: string; value: string }> = [];
  for (const p of props) {
    if (p.currentValue !== null && p.currentValue !== undefined) {
      entries.push({ key: p.key, value: p.currentValue });
    }
  }
  return entries;
}

export class UnknownMapper implements DeviceMapper {
  readonly deviceType = "Unknown" as const;

  matterEndpoints(device: MatterBridgeExposeDevice): readonly EndpointPlan[] {
    if (isSceneDevice(device)) {
      return [sceneActivatorPlan(device)];
    }

    const props = device.unmappedProperties ?? [];
    if (props.length === 0) {
      console.debug("[matter-bridge] bridge.unknown_skipped_no_raw", { logicalDeviceId: device.logicalDeviceId });
      return [];
    }
    const type = BridgedNodeEndpoint.with(ReeveRawServer);
    return [
      {
        type,
        member: singleRef(device.logicalDeviceId),
        defaults: { ...reeveRawDefaults(rawEntriesFromUnmapped(props)) },
      },
    ];
  }

  stateToAttributes(
    member: MemberRef,
    canonicalState: CanonicalStateFrame,
    _descriptor: CapabilityAvailabilityDescriptor,
  ): StateProjection {
    void member;
    void canonicalState;
    return new StateBuilder().build();
  }

  wireCommands(_ctx: CommandWiringContext): void {
  }
}

export const unknownMapper = new UnknownMapper();
