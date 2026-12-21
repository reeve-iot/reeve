import type { CapabilityAvailabilityDescriptor, MatterBridgeExposeDevice } from "../../protocol/index.js";
import type { DeviceMapper, EndpointPlan, StateProjection } from "../DeviceMapper.js";
import type { MemberRef } from "../identifiers.js";
import { CanonicalStateFrame, StateBuilder } from "./mapperShared.js";

export const EV_CHARGER_DEFAULT_ELIGIBLE = false;

export class EvChargerMapper implements DeviceMapper {
  readonly deviceType = "EvCharger" as const;

  matterEndpoints(_device: MatterBridgeExposeDevice): readonly EndpointPlan[] {
    return [];
  }

  stateToAttributes(
    _member: MemberRef,
    _canonicalState: CanonicalStateFrame,
    _descriptor: CapabilityAvailabilityDescriptor,
  ): StateProjection {
    return new StateBuilder().build();
  }
}

export const evChargerMapper = new EvChargerMapper();
