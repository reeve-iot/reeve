import { Endpoint, type EndpointType } from "@matter/main";
import { OnOff } from "@matter/main/clusters/on-off";
import { OnOffLightDevice } from "@matter/main/devices/on-off-light";
import { OnOffPlugInUnitDevice } from "@matter/main/devices/on-off-plug-in-unit";
import { MountedOnOffControlDevice } from "@matter/main/devices/mounted-on-off-control";
import { BridgedDeviceBasicInformationServer } from "@matter/main/behaviors/bridged-device-basic-information";
import { DescriptorServer } from "@matter/main/behaviors/descriptor";
import { DeviceTypeId } from "@matter/types";

import type { CapabilityAvailabilityDescriptor, MatterBridgeExposeDevice, OnOffKind } from "../../protocol/index.js";
import type {
  CommandWiringContext,
  DeviceMapper,
  EndpointPlan,
  StateProjection,
} from "../DeviceMapper.js";
import { ReeveRawServer, reeveRawDefaults } from "./reeveRaw.js";
import { channelRef, type MemberRef } from "../identifiers.js";
import {
  CanonicalStateFrame,
  hasCapability,
  readText,
  readToggle,
  StateBuilder,
} from "./mapperShared.js";
import { channelIsOnKey, makeChannelOnOffServer } from "./onOffChannel.js";
import { resolveChannels } from "../../protocol/canonical.js";

function powerOnBehaviorToStartUp(token: string | undefined): number | null | undefined {
  switch (token) {
    case "stay_off":
      return OnOff.StartUpOnOff.Off;
    case "turn_on":
      return OnOff.StartUpOnOff.On;
    case "previous":
      return null;
    default:
      return undefined;
  }
}

interface OnOffDeviceBase {
  with(...behaviors: unknown[]): EndpointType;
}

export function onOffDeviceBase(device: MatterBridgeExposeDevice, fallback: OnOffKind): OnOffDeviceBase {
  const wire: unknown = device.onOffKind;
  const kind = wire === "light" || wire === "plug" || wire === "switch" ? wire : fallback;
  if (kind === "switch") {
    return MountedOnOffControlDevice.with(DescriptorServer.set({
      deviceTypeList: [
        { deviceType: DeviceTypeId(0x010f), revision: 2 },
        { deviceType: DeviceTypeId(0x010a), revision: 4 },
      ],
    })) as unknown as OnOffDeviceBase;
  }
  return (kind === "light" ? OnOffLightDevice : OnOffPlugInUnitDevice) as unknown as OnOffDeviceBase;
}

const SwitchOnOffServer = makeChannelOnOffServer("switch");


function channelIndices(descriptor: CapabilityAvailabilityDescriptor, root: "switch" | "outlet"): number[] {
  const aggregate = descriptor.capabilities.find((cap) => cap.key === `${root}.channels`);
  const indices = aggregate ? resolveChannels(aggregate).map((channel) => channel.number) : [];
  return indices.length > 0 ? indices : [0];
}

function channelLabel(descriptor: CapabilityAvailabilityDescriptor, root: "switch" | "outlet", index: number): string | undefined {
  const aggregate = descriptor.capabilities.find((cap) => cap.key === `${root}.channels`);
  return aggregate ? resolveChannels(aggregate).find((channel) => channel.number === index)?.label : undefined;
}

function gangEndpointLabel(
  device: MatterBridgeExposeDevice,
  root: "switch" | "outlet",
  index: number,
  channelCount: number,
): string | undefined {
  const label = channelLabel(device.availabilityDescriptor, root, index)?.trim();
  if (label === undefined || label.length === 0 || channelCount <= 1) {
    return undefined;
  }
  const name = device.friendlyName.trim();
  return label.toLowerCase().startsWith(name.toLowerCase()) ? label : `${name} ${label}`;
}

export class SwitchMapper implements DeviceMapper {
  readonly deviceType = "Switch" as const;

  matterEndpoints(device: MatterBridgeExposeDevice): readonly EndpointPlan[] {
    const d = device.availabilityDescriptor;
    const indices = channelIndices(d, "switch");

    const base = onOffDeviceBase(device, "switch");
    const plainType = base.with(
      SwitchOnOffServer,
      BridgedDeviceBasicInformationServer,
      ReeveRawServer,
    );
    return indices.map((index): EndpointPlan => {
      const defaults: Record<string, unknown> = { ...reeveRawDefaults([]) };
      const label = gangEndpointLabel(device, "switch", index, indices.length);
      const plan: EndpointPlan = {
        type: plainType,
        member: channelRef(device.logicalDeviceId, index),
        defaults,
      };
      return label !== undefined ? { ...plan, label } : plan;
    });
  }

  stateToAttributes(
    member: MemberRef,
    canonicalState: CanonicalStateFrame,
    descriptor: CapabilityAvailabilityDescriptor,
  ): StateProjection {
    const channelIndex = member.kind === "channel" ? member.index ?? 0 : 0;
    const b = new StateBuilder();

    const isOnKey = channelIsOnKey("switch", channelIndex);
    const isOn = readToggle(canonicalState, isOnKey);
    if (isOn !== undefined) {
      b.cluster("onOff", "onOff", isOn);
    }

    if (hasCapability(descriptor, "switch.powerOnBehavior")) {
      const startUp = powerOnBehaviorToStartUp(readText(canonicalState, "switch.powerOnBehavior"));
      if (startUp !== undefined) {
        b.cluster("onOff", "startUpOnOff", startUp);
      }
    }

    if (channelIndex === channelIndices(descriptor, "switch")[0]) {
      const backlight = readToggle(canonicalState, "switch.backlight");
      if (backlight !== undefined && hasCapability(descriptor, "switch.backlight")) {
        b.rawEntry("backlight", backlight ? "on" : "off");
      }
      const childLock = readText(canonicalState, "switch.childLock");
      if (childLock !== undefined && hasCapability(descriptor, "switch.childLock")) {
        b.rawEntry("childLock", childLock);
      }
    }

    return b.build();
  }

  wireCommands(ctx: CommandWiringContext): void {
    void (ctx.endpoint as Endpoint);
  }
}

export const switchMapper = new SwitchMapper();

export { channelIndices, channelLabel, gangEndpointLabel, powerOnBehaviorToStartUp };
