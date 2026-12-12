import { Status, StatusResponseError } from "@matter/main/types";
import { OnOffServer } from "@matter/main/behaviors/on-off";
import { OnOff } from "@matter/main/clusters/on-off";
import { OnOffPlugInUnitDevice } from "@matter/main/devices/on-off-plug-in-unit";
import { RelativeHumidityMeasurementServer } from "@matter/main/behaviors/relative-humidity-measurement";
import { BridgedDeviceBasicInformationServer } from "@matter/main/behaviors/bridged-device-basic-information";
import { PowerSourceServer } from "@matter/main/behaviors/power-source";
import { PowerSource } from "@matter/main/clusters/power-source";

import type { CapabilityAvailabilityDescriptor, MatterBridgeExposeDevice } from "../../protocol/index.js";
import type {
  DeviceMapper,
  EndpointPlan,
  StateProjection,
} from "../DeviceMapper.js";
import { getEndpointRuntime } from "../EndpointRuntime.js";
import { ReeveRawServer, reeveRawDefaults } from "./reeveRaw.js";
import { singleRef, type MemberRef } from "../identifiers.js";
import { percentToCentipercent } from "../valueKinds.js";
import { CanonicalStateFrame, hasCapability, readNumber, readText, readToggle, StateBuilder } from "./mapperShared.js";
import { allowedTokensFor, makeModeSelectServer, modeSelectDefaults, tokenToModeIndex } from "./modeSelect.js";

const KEY_IS_ON = "humidifier.isOn";
const KEY_MODE = "humidifier.mode";

class ReeveHumidifierOnOffServer extends OnOffServer.with(OnOff.Feature.Lighting) {
  async #publish(value: boolean): Promise<void> {
    const runtime = getEndpointRuntime(this.endpoint.id);
    if (runtime === undefined) {
      return;
    }
    if (!runtime.descriptor.capabilities.some((c) => c.key === KEY_IS_ON && c.controllable)) {
      console.warn("[matter-bridge] bridge.command_rejected_not_controllable", {
        endpoint: this.endpoint.id,
        key: KEY_IS_ON,
      });
      throw new StatusResponseError("humidifier.isOn is not controllable", Status.UnsupportedAccess);
    }
    const accepted = await runtime.translator.publishAndAwait([{ key: KEY_IS_ON, kind: "Toggle", boolValue: value }]);
    if (!accepted) {
      throw new StatusResponseError("backend rejected humidifier.isOn", Status.Failure);
    }
  }

  override async on(): Promise<void> {
    await this.#publish(true);
    await super.on();
  }

  override async off(): Promise<void> {
    await this.#publish(false);
    await super.off();
  }
}

const HumidifierModeServer = makeModeSelectServer(KEY_MODE, "OpenEnum");

function projectHumidity(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "humidifier.currentHumidity")) {
    const humidity = readNumber(canonicalState, "humidifier.currentHumidity");
    if (humidity !== undefined) {
      b.cluster("relativeHumidityMeasurement", "measuredValue", percentToCentipercent(humidity));
    }
  }

  if (hasCapability(descriptor, "humidifier.targetHumidity")) {
    const target = readNumber(canonicalState, "humidifier.targetHumidity");
    if (target !== undefined) {
      b.rawEntry("targetHumidity", String(target));
    }
  }
}

function projectMode(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, KEY_MODE)) {
    const mode = readText(canonicalState, KEY_MODE);
    if (mode !== undefined) {
      const idx = tokenToModeIndex(allowedTokensFor(descriptor, KEY_MODE), mode);
      if (idx !== undefined) {
        b.cluster("modeSelect", "currentMode", idx);
      }
      b.rawEntry("mode", mode);
    }
  }
}

function projectDeviceClassAndBattery(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "humidifier.deviceClass")) {
    const cls = readText(canonicalState, "humidifier.deviceClass");
    if (cls !== undefined) {
      b.rawEntry("deviceClass", cls);
    }
  }

  if (hasCapability(descriptor, "humidifier.batteryLow")) {
    const low = readToggle(canonicalState, "humidifier.batteryLow");
    if (low !== undefined) {
      b.cluster("powerSource", "batChargeLevel", low ? PowerSource.BatChargeLevel.Warning : PowerSource.BatChargeLevel.Ok);
    }
  }
}

export class HumidifierMapper implements DeviceMapper {
  readonly deviceType = "Humidifier" as const;

  matterEndpoints(device: MatterBridgeExposeDevice): readonly EndpointPlan[] {
    const d = device.availabilityDescriptor;
    const hasHumidity = hasCapability(d, "humidifier.currentHumidity");
    const hasMode = hasCapability(d, KEY_MODE);
    const hasBattery = hasCapability(d, "humidifier.batteryLow");

    const composed: unknown[] = [ReeveHumidifierOnOffServer, BridgedDeviceBasicInformationServer, ReeveRawServer];
    const defaults: Record<string, unknown> = { ...reeveRawDefaults([]), onOff: { onOff: false } };

    if (hasHumidity) {
      composed.push(RelativeHumidityMeasurementServer);
      defaults["relativeHumidityMeasurement"] = { measuredValue: 0 };
    }
    if (hasMode) {
      composed.push(HumidifierModeServer);
      defaults["modeSelect"] = modeSelectDefaults("Mode", allowedTokensFor(d, KEY_MODE));
    }
    if (hasBattery) {
      composed.push(PowerSourceServer.with(PowerSource.Feature.Battery));
      defaults["powerSource"] = {
        status: 1,
        order: 1,
        description: "Battery",
        batChargeLevel: PowerSource.BatChargeLevel.Ok,
        batReplacementNeeded: false,
        batReplaceability: 0,
      };
    }

    const type = OnOffPlugInUnitDevice.with(...(composed as never[]));
    return [{ type, member: singleRef(device.logicalDeviceId), defaults }];
  }

  stateToAttributes(
    _member: MemberRef,
    canonicalState: CanonicalStateFrame,
    descriptor: CapabilityAvailabilityDescriptor,
  ): StateProjection {
    const b = new StateBuilder();

    const isOn = readToggle(canonicalState, KEY_IS_ON);
    if (isOn !== undefined) {
      b.cluster("onOff", "onOff", isOn);
    }

    projectHumidity(b, canonicalState, descriptor);
    projectMode(b, canonicalState, descriptor);
    projectDeviceClassAndBattery(b, canonicalState, descriptor);

    return b.build();
  }
}

export const humidifierMapper = new HumidifierMapper();
