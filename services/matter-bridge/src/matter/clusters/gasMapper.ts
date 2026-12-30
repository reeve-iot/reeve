import { SmokeCoAlarmServer } from "@matter/main/behaviors/smoke-co-alarm";
import { SmokeCoAlarm } from "@matter/main/clusters/smoke-co-alarm";
import { SmokeCoAlarmDevice } from "@matter/main/devices/smoke-co-alarm";
import { BridgedDeviceBasicInformationServer } from "@matter/main/behaviors/bridged-device-basic-information";
import { CarbonMonoxideConcentrationMeasurementServer } from "@matter/main/behaviors/carbon-monoxide-concentration-measurement";
import { CarbonMonoxideConcentrationMeasurement } from "@matter/main/clusters/carbon-monoxide-concentration-measurement";
import { PowerSourceServer } from "@matter/main/behaviors/power-source";
import { PowerSource } from "@matter/main/clusters/power-source";

import type { CapabilityAvailabilityDescriptor, MatterBridgeExposeDevice } from "../../protocol/index.js";
import type {
  DeviceMapper,
  EndpointPlan,
  StateProjection,
} from "../DeviceMapper.js";
import { ReeveRawServer, reeveRawDefaults } from "./reeveRaw.js";
import { singleRef, type MemberRef } from "../identifiers.js";
import { batteryPercentToHalfPercent } from "../valueKinds.js";
import { CanonicalStateFrame, hasCapability, readNumber, readText, readToggle, StateBuilder } from "./mapperShared.js";
import { conditionToExpressed, detectToAlarmState, isRaised } from "./smokeCoMapper.js";

export class GasMapper implements DeviceMapper {
  readonly deviceType = "GasDetector" as const;

  matterEndpoints(device: MatterBridgeExposeDevice): readonly EndpointPlan[] {
    const d = device.availabilityDescriptor;
    const hasConcentration = hasCapability(d, "gasdetector.gasConcentration");
    const hasBattery = hasCapability(d, "gasdetector.batteryLevel") || hasCapability(d, "gasdetector.batteryLow");

    const composed: unknown[] = [
      SmokeCoAlarmServer.with(SmokeCoAlarm.Feature.CoAlarm),
      BridgedDeviceBasicInformationServer,
      ReeveRawServer,
    ];
    const defaults: Record<string, unknown> = {
      ...reeveRawDefaults([]),
      smokeCoAlarm: {
        expressedState: SmokeCoAlarm.ExpressedState.Normal,
        coState: SmokeCoAlarm.AlarmState.Normal,
        batteryAlert: SmokeCoAlarm.AlarmState.Normal,
        testInProgress: false,
        hardwareFaultAlert: false,
        endOfServiceAlert: SmokeCoAlarm.EndOfService.Normal,
        deviceMuted: SmokeCoAlarm.MuteState.NotMuted,
      },
    };

    if (hasConcentration) {
      composed.push(
        CarbonMonoxideConcentrationMeasurementServer.with(
          CarbonMonoxideConcentrationMeasurement.Feature.NumericMeasurement,
        ),
      );
      defaults["carbonMonoxideConcentrationMeasurement"] = {
        measuredValue: 0,
        measurementUnit: 0,
        measurementMedium: 0,
      };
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
        batPercentRemaining: 200,
      };
    }

    const type = SmokeCoAlarmDevice.with(...(composed as never[]));
    return [{ type, member: singleRef(device.logicalDeviceId), defaults }];
  }

  stateToAttributes(
    _member: MemberRef,
    canonicalState: CanonicalStateFrame,
    descriptor: CapabilityAvailabilityDescriptor,
  ): StateProjection {
    const b = new StateBuilder();
    const alarmState = readText(canonicalState, "gasdetector.alarmState");

    const gasActive = projectGasDetected(b, canonicalState, descriptor, alarmState);
    projectAlarmAndConcentration(b, canonicalState, descriptor, alarmState, gasActive);
    projectTestMode(b, canonicalState, descriptor, alarmState, gasActive);
    projectBattery(b, canonicalState, descriptor);
    projectAlerts(b, canonicalState, descriptor);

    return b.build();
  }
}

function projectGasDetected(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
  alarmState: string | undefined,
): boolean {
  let gasActive = false;
  if (hasCapability(descriptor, "gasdetector.gasDetected")) {
    const detected = readToggle(canonicalState, "gasdetector.gasDetected");
    if (detected !== undefined) {
      gasActive = detected;
      b.cluster("smokeCoAlarm", "coState", detectToAlarmState(detected, alarmState));
      b.rawEntry("gasDetected", detected ? "true" : "false");
    }
  }
  return gasActive;
}

function projectAlarmAndConcentration(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
  alarmState: string | undefined,
  gasActive: boolean,
): void {
  if (hasCapability(descriptor, "gasdetector.alarmState") && alarmState !== undefined) {
    b.cluster(
      "smokeCoAlarm",
      "expressedState",
      conditionToExpressed({
        alarmState,
        smokeActive: false,
        coActive: gasActive,
        hasSmokeChannel: false,
        reportsDetection: hasCapability(descriptor, "gasdetector.gasDetected"),
        faultDetected: isRaised(canonicalState, descriptor, "gasdetector.faultDetected"),
        endOfLife: isRaised(canonicalState, descriptor, "gasdetector.endOfLife"),
      }),
    );
  }

  if (hasCapability(descriptor, "gasdetector.gasConcentration")) {
    const ppm = readNumber(canonicalState, "gasdetector.gasConcentration");
    if (ppm !== undefined) {
      b.cluster("carbonMonoxideConcentrationMeasurement", "measuredValue", ppm);
      b.rawEntry("gasConcentration", String(ppm));
    }
  }
}

function projectTestMode(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
  alarmState: string | undefined,
  gasActive: boolean,
): void {
  if (hasCapability(descriptor, "gasdetector.testMode")) {
    const test = readToggle(canonicalState, "gasdetector.testMode");
    if (test !== undefined) {
      const safeToTest = !gasActive && (alarmState === undefined || alarmState === "normal");
      b.cluster("smokeCoAlarm", "testInProgress", test && safeToTest);
      if (test && safeToTest) {
        b.cluster("smokeCoAlarm", "expressedState", SmokeCoAlarm.ExpressedState.Testing);
      }
    }
  }
}

function projectBattery(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "gasdetector.batteryLevel")) {
    const pct = readNumber(canonicalState, "gasdetector.batteryLevel");
    if (pct !== undefined) {
      b.cluster("powerSource", "batPercentRemaining", batteryPercentToHalfPercent(pct));
    }
  }
  if (hasCapability(descriptor, "gasdetector.batteryLow")) {
    const low = readToggle(canonicalState, "gasdetector.batteryLow");
    if (low !== undefined) {
      b.cluster("smokeCoAlarm", "batteryAlert", low ? SmokeCoAlarm.AlarmState.Warning : SmokeCoAlarm.AlarmState.Normal);
    }
  }
}

function projectAlerts(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "gasdetector.endOfLife")) {
    const eol = readToggle(canonicalState, "gasdetector.endOfLife");
    if (eol !== undefined) {
      b.cluster("smokeCoAlarm", "endOfServiceAlert", eol ? SmokeCoAlarm.EndOfService.Expired : SmokeCoAlarm.EndOfService.Normal);
    }
  }
  if (hasCapability(descriptor, "gasdetector.faultDetected")) {
    const fault = readToggle(canonicalState, "gasdetector.faultDetected");
    if (fault !== undefined) {
      b.cluster("smokeCoAlarm", "hardwareFaultAlert", fault);
    }
  }
  projectMuteAndSensitivity(b, canonicalState, descriptor);
}

function projectMuteAndSensitivity(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "gasdetector.muted")) {
    const muted = readToggle(canonicalState, "gasdetector.muted");
    if (muted !== undefined) {
      b.cluster("smokeCoAlarm", "deviceMuted", muted ? SmokeCoAlarm.MuteState.Muted : SmokeCoAlarm.MuteState.NotMuted);
    }
  }
  if (hasCapability(descriptor, "gasdetector.sensitivity")) {
    const sensitivity = readText(canonicalState, "gasdetector.sensitivity");
    if (sensitivity !== undefined) {
      b.rawEntry("sensitivity", sensitivity);
    }
  }
}

export const gasMapper = new GasMapper();
