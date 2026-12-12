import { SwitchServer } from "@matter/main/behaviors/switch";
import { PowerSourceServer } from "@matter/main/behaviors/power-source";
import { Switch } from "@matter/main/clusters/switch";
import { PowerSource } from "@matter/main/clusters/power-source";
import { GenericSwitchDevice } from "@matter/main/devices/generic-switch";
import { BridgedDeviceBasicInformationServer } from "@matter/main/behaviors/bridged-device-basic-information";

import type {
  CanonicalUnmappedProperty,
  CapabilityAvailabilityDescriptor,
  MatterBridgeExposeDevice,
} from "../../protocol/index.js";
import type {
  DeviceMapper,
  EndpointPlan,
  StateProjection,
} from "../DeviceMapper.js";
import { buttonRef, type MemberRef } from "../identifiers.js";
import { batteryPercentToHalfPercent } from "../valueKinds.js";
import { CanonicalStateFrame, hasCapability, readNumber, readToggle, StateBuilder } from "./mapperShared.js";
import { resolveChannels } from "../../protocol/canonical.js";

const KEY_BUTTON = "scenecontroller.button";

const KEY_CHANNELS = "scenecontroller.channels";
const KEY_BATTERY_LEVEL = "scenecontroller.batteryLevel";
const KEY_BATTERY_LOW = "scenecontroller.batteryLow";

const SceneSwitchServer = SwitchServer.with(
  Switch.Feature.MomentarySwitch,
  Switch.Feature.MomentarySwitchRelease,
  Switch.Feature.MomentarySwitchMultiPress,
);

function buttonChannels(device: MatterBridgeExposeDevice) {
  return declaredButtonChannels(device.availabilityDescriptor);
}

function declaredButtonChannels(descriptor: CapabilityAvailabilityDescriptor) {
  const cap = descriptor.capabilities.find((c) => c.key === KEY_CHANNELS);
  return cap ? resolveChannels(cap) : [];
}

export function buttonCountOf(device: MatterBridgeExposeDevice): number {
  const channels = buttonChannels(device);
  if (channels.length > 0) {
    return channels.length;
  }
  const props: readonly CanonicalUnmappedProperty[] = device.unmappedProperties ?? [];
  const count = props.find((p) => p.key === "buttonCount")?.currentValue;
  const n = count !== null && count !== undefined ? Number.parseInt(count, 10) : Number.NaN;
  return Number.isFinite(n) && n > 0 ? n : 1;
}

function buttonLabel(device: MatterBridgeExposeDevice, index: number, position: number): string {
  const channelLabel = buttonChannels(device).find((l) => l.number === index)?.label;
  if (channelLabel !== undefined && channelLabel !== "") {
    return channelLabel;
  }
  const props: readonly CanonicalUnmappedProperty[] = device.unmappedProperties ?? [];
  const label = props.find((p) => p.key === `button${index}`)?.currentValue;
  return label !== null && label !== undefined && label !== "" ? label : `Button ${position + 1}`;
}

function hasBattery(descriptor: CapabilityAvailabilityDescriptor): boolean {
  return hasCapability(descriptor, KEY_BATTERY_LEVEL) || hasCapability(descriptor, KEY_BATTERY_LOW);
}

function projectBattery(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, KEY_BATTERY_LEVEL)) {
    const pct = readNumber(canonicalState, KEY_BATTERY_LEVEL);
    if (pct !== undefined) {
      b.cluster("powerSource", "batPercentRemaining", batteryPercentToHalfPercent(pct));
    }
  }
  if (hasCapability(descriptor, KEY_BATTERY_LOW)) {
    const low = readToggle(canonicalState, KEY_BATTERY_LOW);
    if (low !== undefined) {
      b.cluster("powerSource", "batChargeLevel", low ? PowerSource.BatChargeLevel.Warning : PowerSource.BatChargeLevel.Ok);
    }
  }
}

export class SceneControllerMapper implements DeviceMapper {
  readonly deviceType = "SceneController" as const;

  matterEndpoints(device: MatterBridgeExposeDevice): readonly EndpointPlan[] {
    const count = buttonCountOf(device);
    const battery = hasBattery(device.availabilityDescriptor);
    const plainType = GenericSwitchDevice.with(SceneSwitchServer, BridgedDeviceBasicInformationServer);
    const batteryType = GenericSwitchDevice.with(
      SceneSwitchServer,
      BridgedDeviceBasicInformationServer,
      PowerSourceServer.with(PowerSource.Feature.Battery),
    );

    const plans: EndpointPlan[] = [];
    const declaredNumbers = buttonChannels(device).map((channel) => channel.number);
    for (let position = 0; position < count; position++) {
      const i = declaredNumbers[position] ?? position;
      const carriesBattery = battery && position === 0;
      const defaults: Record<string, unknown> = {
        switch: {
          numberOfPositions: 2,
          currentPosition: 0,
          multiPressMax: 8,
        },
      };
      if (carriesBattery) {
        defaults["powerSource"] = {
          status: 1,
          order: 1,
          description: "Battery",
          batChargeLevel: 0,
          batReplacementNeeded: false,
          batReplaceability: 0,
          batPercentRemaining: 200,
        };
      }
      plans.push({
        type: carriesBattery ? batteryType : plainType,
        member: buttonRef(device.logicalDeviceId, i),
        label: `${device.friendlyName} ${buttonLabel(device, i, position)}`,
        defaults,
      });
    }
    return plans;
  }

  stateToAttributes(
    member: MemberRef,
    canonicalState: CanonicalStateFrame,
    descriptor: CapabilityAvailabilityDescriptor,
  ): StateProjection {
    const b = new StateBuilder();
    const myIndex = member.kind === "button" ? member.index ?? 0 : 0;
    const firstDeclaredNumber = declaredButtonChannels(descriptor)[0]?.number ?? 0;
    const pressed = readNumber(canonicalState, KEY_BUTTON);
    if (pressed !== undefined) {
      b.cluster("switch", "currentPosition", Math.round(pressed) === myIndex ? 1 : 0);
    }

    if (myIndex === firstDeclaredNumber) {
      projectBattery(b, canonicalState, descriptor);
    }
    return b.build();
  }
}

export const sceneControllerMapper = new SceneControllerMapper();
