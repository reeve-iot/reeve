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

export function detectToAlarmState(detected: boolean, alarmState: string | undefined): SmokeCoAlarm.AlarmState {
  if (!detected) {
    return SmokeCoAlarm.AlarmState.Normal;
  }
  return alarmState === "warning" ? SmokeCoAlarm.AlarmState.Warning : SmokeCoAlarm.AlarmState.Critical;
}

export interface DetectorCondition {
  readonly alarmState: string;
  readonly smokeActive: boolean;
  readonly coActive: boolean;
  readonly hasSmokeChannel: boolean;
  readonly reportsDetection: boolean;
  readonly faultDetected: boolean;
  readonly endOfLife: boolean;
}

export function conditionToExpressed(condition: DetectorCondition): SmokeCoAlarm.ExpressedState {
  const { alarmState, smokeActive, coActive, hasSmokeChannel, reportsDetection } = condition;
  const detected = smokeActive || coActive || (!reportsDetection && alarmState === "critical");
  if (!detected && condition.faultDetected) {
    return SmokeCoAlarm.ExpressedState.HardwareFault;
  }
  if (!detected && condition.endOfLife) {
    return SmokeCoAlarm.ExpressedState.EndOfService;
  }
  if (alarmState === "normal") {
    return SmokeCoAlarm.ExpressedState.Normal;
  }
  if (!hasSmokeChannel || (coActive && !smokeActive)) {
    return SmokeCoAlarm.ExpressedState.CoAlarm;
  }
  return SmokeCoAlarm.ExpressedState.SmokeAlarm;
}

export function isRaised(
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
  key: string,
): boolean {
  return hasCapability(descriptor, key) && readToggle(canonicalState, key) === true;
}

export function sensitivityToMatter(token: string | undefined): SmokeCoAlarm.Sensitivity | undefined {
  switch (token) {
    case "high":
      return SmokeCoAlarm.Sensitivity.High;
    case "standard":
      return SmokeCoAlarm.Sensitivity.Standard;
    case "low":
      return SmokeCoAlarm.Sensitivity.Low;
    default:
      return undefined;
  }
}

function hasCoAlarm(d: CapabilityAvailabilityDescriptor): boolean {
  return hasCapability(d, "smokecodetector.coDetected") || hasCapability(d, "smokecodetector.coPpm");
}

function hasSmokeAlarm(d: CapabilityAvailabilityDescriptor): boolean {
  return hasCapability(d, "smokecodetector.smokeDetected") || !hasCoAlarm(d);
}

export class SmokeCoMapper implements DeviceMapper {
  readonly deviceType = "SmokeCoDetector" as const;

  matterEndpoints(device: MatterBridgeExposeDevice): readonly EndpointPlan[] {
    const d = device.availabilityDescriptor;
    const hasSmoke = hasSmokeAlarm(d);
    const hasCo = hasCoAlarm(d);
    const hasCoPpm = hasCapability(d, "smokecodetector.coPpm");
    const hasBattery =
      hasCapability(d, "smokecodetector.batteryLevel") || hasCapability(d, "smokecodetector.batteryLow");
    const hasSensitivity = hasCapability(d, "smokecodetector.sensitivity");

    const features: Array<SmokeCoAlarm.Feature> = [];
    if (hasSmoke) {
      features.push(SmokeCoAlarm.Feature.SmokeAlarm);
    }
    if (hasCo) {
      features.push(SmokeCoAlarm.Feature.CoAlarm);
    }

    const composed: unknown[] = [
      SmokeCoAlarmServer.with(...features),
      BridgedDeviceBasicInformationServer,
      ReeveRawServer,
    ];
    const defaults: Record<string, unknown> = {
      ...reeveRawDefaults([]),
      smokeCoAlarm: {
        expressedState: SmokeCoAlarm.ExpressedState.Normal,
        batteryAlert: SmokeCoAlarm.AlarmState.Normal,
        testInProgress: false,
        hardwareFaultAlert: false,
        endOfServiceAlert: SmokeCoAlarm.EndOfService.Normal,
        ...(features.includes(SmokeCoAlarm.Feature.SmokeAlarm)
          ? { smokeState: SmokeCoAlarm.AlarmState.Normal }
          : {}),
        ...(features.includes(SmokeCoAlarm.Feature.CoAlarm) ? { coState: SmokeCoAlarm.AlarmState.Normal } : {}),
        ...(hasSensitivity && hasSmoke ? { smokeSensitivityLevel: SmokeCoAlarm.Sensitivity.Standard } : {}),
        deviceMuted: SmokeCoAlarm.MuteState.NotMuted,
      },
    };

    if (hasCoPpm) {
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
    const alarmState = readText(canonicalState, "smokecodetector.alarmState");

    const smokeActive = projectSmokeDetected(b, canonicalState, descriptor, alarmState);
    const coActive = projectCoDetected(b, canonicalState, descriptor, alarmState);

    if (hasCapability(descriptor, "smokecodetector.alarmState") && alarmState !== undefined) {
      b.cluster(
        "smokeCoAlarm",
        "expressedState",
        conditionToExpressed({
          alarmState,
          smokeActive,
          coActive,
          hasSmokeChannel: hasSmokeAlarm(descriptor),
          reportsDetection:
            hasCapability(descriptor, "smokecodetector.smokeDetected") ||
            hasCapability(descriptor, "smokecodetector.coDetected"),
          faultDetected: isRaised(canonicalState, descriptor, "smokecodetector.faultDetected"),
          endOfLife: isRaised(canonicalState, descriptor, "smokecodetector.endOfLife"),
        }),
      );
    }

    projectCoPpm(b, canonicalState, descriptor);
    projectTestMode(b, canonicalState, descriptor, alarmState, smokeActive, coActive);
    projectBattery(b, canonicalState, descriptor);
    projectAlerts(b, canonicalState, descriptor);
    projectSensitivity(b, canonicalState, descriptor);

    return b.build();
  }
}

function projectSmokeDetected(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
  alarmState: string | undefined,
): boolean {
  let smokeActive = false;
  if (hasCapability(descriptor, "smokecodetector.smokeDetected")) {
    const detected = readToggle(canonicalState, "smokecodetector.smokeDetected");
    if (detected !== undefined) {
      smokeActive = detected;
      b.cluster("smokeCoAlarm", "smokeState", detectToAlarmState(detected, alarmState));
    }
  }
  return smokeActive;
}

function projectCoDetected(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
  alarmState: string | undefined,
): boolean {
  let coActive = false;
  if (hasCapability(descriptor, "smokecodetector.coDetected")) {
    const detected = readToggle(canonicalState, "smokecodetector.coDetected");
    if (detected !== undefined) {
      coActive = detected;
      b.cluster("smokeCoAlarm", "coState", detectToAlarmState(detected, alarmState));
    }
  }
  return coActive;
}

function projectCoPpm(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "smokecodetector.coPpm")) {
    const ppm = readNumber(canonicalState, "smokecodetector.coPpm");
    if (ppm !== undefined) {
      b.cluster("carbonMonoxideConcentrationMeasurement", "measuredValue", ppm);
    }
  }
}

function projectTestMode(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
  alarmState: string | undefined,
  smokeActive: boolean,
  coActive: boolean,
): void {
  if (hasCapability(descriptor, "smokecodetector.testMode")) {
    const test = readToggle(canonicalState, "smokecodetector.testMode");
    if (test !== undefined) {
      const safeToTest = !smokeActive && !coActive && (alarmState === undefined || alarmState === "normal");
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
  if (hasCapability(descriptor, "smokecodetector.batteryLevel")) {
    const pct = readNumber(canonicalState, "smokecodetector.batteryLevel");
    if (pct !== undefined) {
      b.cluster("powerSource", "batPercentRemaining", batteryPercentToHalfPercent(pct));
    }
  }
  if (hasCapability(descriptor, "smokecodetector.batteryLow")) {
    const low = readToggle(canonicalState, "smokecodetector.batteryLow");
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
  if (hasCapability(descriptor, "smokecodetector.endOfLife")) {
    const eol = readToggle(canonicalState, "smokecodetector.endOfLife");
    if (eol !== undefined) {
      b.cluster("smokeCoAlarm", "endOfServiceAlert", eol ? SmokeCoAlarm.EndOfService.Expired : SmokeCoAlarm.EndOfService.Normal);
    }
  }
  if (hasCapability(descriptor, "smokecodetector.faultDetected")) {
    const fault = readToggle(canonicalState, "smokecodetector.faultDetected");
    if (fault !== undefined) {
      b.cluster("smokeCoAlarm", "hardwareFaultAlert", fault);
    }
  }
  if (hasCapability(descriptor, "smokecodetector.muted")) {
    const muted = readToggle(canonicalState, "smokecodetector.muted");
    if (muted !== undefined) {
      b.cluster("smokeCoAlarm", "deviceMuted", muted ? SmokeCoAlarm.MuteState.Muted : SmokeCoAlarm.MuteState.NotMuted);
    }
  }
}

function projectSensitivity(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "smokecodetector.sensitivity")) {
    const sensitivity = readText(canonicalState, "smokecodetector.sensitivity");
    if (sensitivity !== undefined) {
      const matter = sensitivityToMatter(sensitivity);
      if (matter !== undefined && hasSmokeAlarm(descriptor)) {
        b.cluster("smokeCoAlarm", "smokeSensitivityLevel", matter);
      }
      b.rawEntry("sensitivity", sensitivity);
    }
  }
}

export const smokeCoMapper = new SmokeCoMapper();
