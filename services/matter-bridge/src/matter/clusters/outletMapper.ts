import { BridgedDeviceBasicInformationServer } from "@matter/main/behaviors/bridged-device-basic-information";
import { ElectricalPowerMeasurementServer } from "@matter/main/behaviors/electrical-power-measurement";
import { ElectricalEnergyMeasurementServer } from "@matter/main/behaviors/electrical-energy-measurement";
import { ElectricalPowerMeasurement } from "@matter/main/clusters/electrical-power-measurement";
import { ElectricalEnergyMeasurement } from "@matter/main/clusters/electrical-energy-measurement";

import type { CapabilityAvailabilityDescriptor, MatterBridgeExposeDevice } from "../../protocol/index.js";
import type {
  DeviceMapper,
  EndpointPlan,
  StateProjection,
} from "../DeviceMapper.js";
import { ReeveRawServer, reeveRawDefaults } from "./reeveRaw.js";
import { channelRef, type MemberRef } from "../identifiers.js";
import { scaleToMilliBigInt } from "../valueKinds.js";
import {
  CanonicalStateFrame,
  hasCapability,
  readNumber,
  readText,
  readToggle,
  StateBuilder,
} from "./mapperShared.js";
import { channelIsOnKey, makeChannelOnOffServer } from "./onOffChannel.js";
import { channelIndices, gangEndpointLabel, onOffDeviceBase, powerOnBehaviorToStartUp } from "./switchMapper.js";

const OutletOnOffServer = makeChannelOnOffServer("outlet");

const ZERO_ACCURACY = {
  measurementType: 0,
  measured: false,
  minMeasuredValue: 0,
  maxMeasuredValue: 0,
  accuracyRanges: [{ rangeMin: 0, rangeMax: 0, percentMax: 0 }],
};

function hasMetering(descriptor: CapabilityAvailabilityDescriptor): boolean {
  return (
    hasCapability(descriptor, "outlet.power.power") ||
    hasCapability(descriptor, "outlet.power.energy") ||
    hasCapability(descriptor, "outlet.power.voltage") ||
    hasCapability(descriptor, "outlet.power.current")
  );
}

function projectPower(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  const power = readNumber(canonicalState, "outlet.power.power");
  if (power !== undefined && hasCapability(descriptor, "outlet.power.power")) {
    b.cluster("electricalPowerMeasurement", "activePower", scaleToMilliBigInt(power));
  }
  const voltage = readNumber(canonicalState, "outlet.power.voltage");
  if (voltage !== undefined && hasCapability(descriptor, "outlet.power.voltage")) {
    b.cluster("electricalPowerMeasurement", "rmsVoltage", scaleToMilliBigInt(voltage));
  }
  const current = readNumber(canonicalState, "outlet.power.current");
  if (current !== undefined && hasCapability(descriptor, "outlet.power.current")) {
    b.cluster("electricalPowerMeasurement", "activeCurrent", scaleToMilliBigInt(current));
  }
  const energy = readNumber(canonicalState, "outlet.power.energy");
  if (energy !== undefined && hasCapability(descriptor, "outlet.power.energy")) {
    b.cluster("electricalEnergyMeasurement", "cumulativeEnergyImported", {
      energy: scaleToMilliBigInt(energy),
    });
  }
}

function projectBacklightAndChildLock(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  const backlight = readToggle(canonicalState, "outlet.backlight");
  if (backlight !== undefined && hasCapability(descriptor, "outlet.backlight")) {
    b.rawEntry("backlight", backlight ? "on" : "off");
  }
  const childLock = readText(canonicalState, "outlet.childLock");
  if (childLock !== undefined && hasCapability(descriptor, "outlet.childLock")) {
    b.rawEntry("childLock", childLock);
  }
}

export class OutletMapper implements DeviceMapper {
  readonly deviceType = "Outlet" as const;

  matterEndpoints(device: MatterBridgeExposeDevice): readonly EndpointPlan[] {
    const indices = channelIndices(device.availabilityDescriptor, "outlet");
    const descriptor = device.availabilityDescriptor;
    const metering = hasMetering(descriptor);

    const EPM = ElectricalPowerMeasurementServer.with(ElectricalPowerMeasurement.Feature.AlternatingCurrent);
    const EEM = ElectricalEnergyMeasurementServer.with(
      ElectricalEnergyMeasurement.Feature.ImportedEnergy,
      ElectricalEnergyMeasurement.Feature.CumulativeEnergy,
    );

    const base = onOffDeviceBase(device, "plug");
    const buildType = (metered: boolean) => {
      const behaviors: unknown[] = [OutletOnOffServer, BridgedDeviceBasicInformationServer, ReeveRawServer];
      if (metered) {
        behaviors.push(EPM, EEM);
      }
      return base.with(...behaviors);
    };

    return indices.map((index): EndpointPlan => {
      const isFirstGang = index === indices[0];
      const isMeteredGang = metering && isFirstGang;
      const defaults: Record<string, unknown> = { ...reeveRawDefaults([]) };
      if (isMeteredGang) {
        defaults["electricalPowerMeasurement"] = {
          powerMode: 2,
          numberOfMeasurementTypes: 1,
          accuracy: [ZERO_ACCURACY],
          ranges: [],
          activePower: 0,
          rmsVoltage: 0,
          activeCurrent: 0,
        };
        defaults["electricalEnergyMeasurement"] = {
          accuracy: ZERO_ACCURACY,
          cumulativeEnergyImported: { energy: 0n },
        };
      }
      const label = gangEndpointLabel(device, "outlet", index, indices.length);
      const plan: EndpointPlan = {
        type: buildType(isMeteredGang),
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
    const indices = channelIndices(descriptor, "outlet");
    const channelIndex = member.kind === "channel" ? member.index ?? 0 : 0;
    const b = new StateBuilder();

    const isOn = readToggle(canonicalState, channelIsOnKey("outlet", channelIndex));
    if (isOn !== undefined) {
      b.cluster("onOff", "onOff", isOn);
    }

    if (hasCapability(descriptor, "outlet.powerOnBehavior")) {
      const startUp = powerOnBehaviorToStartUp(readText(canonicalState, "outlet.powerOnBehavior"));
      if (startUp !== undefined) {
        b.cluster("onOff", "startUpOnOff", startUp);
      }
    }

    const meteredGang = indices[0] ?? 0;
    if (channelIndex === meteredGang) {
      projectPower(b, canonicalState, descriptor);
    }

    if (channelIndex === (indices[0] ?? 0)) {
      projectBacklightAndChildLock(b, canonicalState, descriptor);
    }

    return b.build();
  }
}

export const outletMapper = new OutletMapper();
