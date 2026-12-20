import { AirQualitySensorDevice } from "@matter/main/devices/air-quality-sensor";
import { OccupancySensorDevice } from "@matter/main/devices/occupancy-sensor";
import { ContactSensorDevice } from "@matter/main/devices/contact-sensor";
import { TemperatureSensorDevice } from "@matter/main/devices/temperature-sensor";
import { HumiditySensorDevice } from "@matter/main/devices/humidity-sensor";
import { LightSensorDevice } from "@matter/main/devices/light-sensor";
import { WaterLeakDetectorDevice } from "@matter/main/devices/water-leak-detector";
import { RainSensorDevice } from "@matter/main/devices/rain-sensor";
import { WaterFreezeDetectorDevice } from "@matter/main/devices/water-freeze-detector";
import { BridgedDeviceBasicInformationServer } from "@matter/main/behaviors/bridged-device-basic-information";
import { TemperatureMeasurementServer } from "@matter/main/behaviors/temperature-measurement";
import { RelativeHumidityMeasurementServer } from "@matter/main/behaviors/relative-humidity-measurement";
import { IlluminanceMeasurementServer } from "@matter/main/behaviors/illuminance-measurement";
import { PressureMeasurementServer } from "@matter/main/behaviors/pressure-measurement";
import { OccupancySensingServer } from "@matter/main/behaviors/occupancy-sensing";
import { OccupancySensing } from "@matter/main/clusters/occupancy-sensing";
import { PowerSourceServer } from "@matter/main/behaviors/power-source";
import { PowerSource } from "@matter/main/clusters/power-source";
import { AirQuality } from "@matter/main/clusters/air-quality";
import { CarbonDioxideConcentrationMeasurementServer } from "@matter/main/behaviors/carbon-dioxide-concentration-measurement";
import { CarbonDioxideConcentrationMeasurement } from "@matter/main/clusters/carbon-dioxide-concentration-measurement";
import { TotalVolatileOrganicCompoundsConcentrationMeasurementServer } from "@matter/main/behaviors/total-volatile-organic-compounds-concentration-measurement";
import { TotalVolatileOrganicCompoundsConcentrationMeasurement } from "@matter/main/clusters/total-volatile-organic-compounds-concentration-measurement";
import { Pm1ConcentrationMeasurementServer } from "@matter/main/behaviors/pm1-concentration-measurement";
import { Pm1ConcentrationMeasurement } from "@matter/main/clusters/pm1-concentration-measurement";
import { Pm25ConcentrationMeasurementServer } from "@matter/main/behaviors/pm25-concentration-measurement";
import { Pm25ConcentrationMeasurement } from "@matter/main/clusters/pm25-concentration-measurement";
import { Pm10ConcentrationMeasurementServer } from "@matter/main/behaviors/pm10-concentration-measurement";
import { Pm10ConcentrationMeasurement } from "@matter/main/clusters/pm10-concentration-measurement";
import { FormaldehydeConcentrationMeasurementServer } from "@matter/main/behaviors/formaldehyde-concentration-measurement";
import { FormaldehydeConcentrationMeasurement } from "@matter/main/clusters/formaldehyde-concentration-measurement";
import { AirQualityServer } from "@matter/main/behaviors/air-quality";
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
import { channelRef, singleRef, type MemberRef } from "../identifiers.js";
import {
  batteryPercentToHalfPercent,
  celsiusToCentidegrees,
  hectopascalToMatterPressure,
  luxToMatter,
  percentToCentipercent,
  scaleToMilliBigInt,
} from "../valueKinds.js";
import { CanonicalStateFrame, hasCapability, readNumber, readText, readToggle, StateBuilder } from "./mapperShared.js";

const BOOLEAN_FANOUT_KEYS = [
  "sensor.contactOpen",
  "sensor.leakDetected",
  "sensor.vibrationDetected",
  "sensor.tamperDetected",
  "sensor.gasDetected",
  "sensor.rainDetected",
  "sensor.freezeDetected",
] as const;

const OCCUPANCY_KEYS = ["sensor.motionDetected", "sensor.occupancyDetected", "sensor.presenceDetected"] as const;

function occupancyFeatures(d: CapabilityAvailabilityDescriptor): OccupancySensing.Feature[] {
  const features = [OccupancySensing.Feature.OccupancyEvent];
  if (hasCapability(d, "sensor.motionDetected")) features.push(OccupancySensing.Feature.PassiveInfrared);
  if (hasCapability(d, "sensor.presenceDetected")) features.push(OccupancySensing.Feature.Radar);
  if (hasCapability(d, "sensor.occupancyDetected")) features.push(OccupancySensing.Feature.Other);
  return features;
}

const CONCENTRATION_DEFAULT = { measuredValue: 0, measurementUnit: 0, measurementMedium: 0 };

const ELECTRICAL_POWER_KEYS = ["sensor.power", "sensor.voltage", "sensor.current"] as const;
const ELECTRICAL_ENERGY_KEY = "sensor.energy";

const ZERO_ACCURACY = {
  measurementType: 0,
  measured: false,
  minMeasuredValue: 0,
  maxMeasuredValue: 0,
  accuracyRanges: [{ rangeMin: 0, rangeMax: 0, percentMax: 0 }],
};

function hasAny(d: CapabilityAvailabilityDescriptor, keys: readonly string[]): boolean {
  return keys.some((k) => hasCapability(d, k));
}

function booleanDeviceType(key: string) {
  switch (key) {
    case "sensor.leakDetected":
      return WaterLeakDetectorDevice;
    case "sensor.rainDetected":
      return RainSensorDevice;
    case "sensor.freezeDetected":
      return WaterFreezeDetectorDevice;
    default:
      return ContactSensorDevice;
  }
}

function declaredBooleanFanout(d: CapabilityAvailabilityDescriptor): string[] {
  return BOOLEAN_FANOUT_KEYS.filter((k) => hasCapability(d, k));
}

function hasBatteryCapability(d: CapabilityAvailabilityDescriptor): boolean {
  return hasCapability(d, "sensor.batteryLevel") || hasCapability(d, "sensor.batteryLow");
}

const BATTERY_DEFAULTS = {
  status: 1,
  order: 1,
  description: "Battery",
  batChargeLevel: 0,
  batReplacementNeeded: false,
  batReplaceability: 0,
  batPercentRemaining: 200,
};

function batteryRidesTheBoolean(d: CapabilityAvailabilityDescriptor): boolean {
  if (!hasBatteryCapability(d) || declaredBooleanFanout(d).length === 0) {
    return false;
  }
  return !hasAny(d, OCCUPANCY_KEYS) && !hasCapability(d, "sensor.airQualityIndex") && !hasAnyMeasurement(d);
}

function hasAnyMeasurement(d: CapabilityAvailabilityDescriptor): boolean {
  return [
    "sensor.temperature",
    "sensor.humidity",
    "sensor.illuminance",
    "sensor.pressure",
    "sensor.co2",
    "sensor.voc",
    "sensor.pm1",
    "sensor.pm25",
    "sensor.pm10",
    "sensor.formaldehyde",
    "sensor.power",
    "sensor.energy",
    "sensor.voltage",
    "sensor.current",
  ].some((k) => hasCapability(d, k));
}

export class SensorMapper implements DeviceMapper {
  readonly deviceType = "Sensor" as const;

  matterEndpoints(device: MatterBridgeExposeDevice): readonly EndpointPlan[] {
    const d = device.availabilityDescriptor;
    const plans: EndpointPlan[] = [];

    const batteryOnBoolean = batteryRidesTheBoolean(d);

    const primaryType = this.#primaryEndpointType(d, batteryOnBoolean);
    if (primaryType !== undefined) {
      plans.push({
        type: primaryType.type,
        member: singleRef(device.logicalDeviceId),
        defaults: primaryType.defaults,
      });
    }

    const booleans = declaredBooleanFanout(d);
    booleans.forEach((key, i) => {
      const dev = booleanDeviceType(key);
      const hostsBattery = batteryOnBoolean && i === 0;
      const behaviors: unknown[] = [BridgedDeviceBasicInformationServer];
      const defaults: Record<string, unknown> = { booleanState: { stateValue: key === "sensor.contactOpen" } };
      if (hostsBattery) {
        behaviors.push(PowerSourceServer.with(PowerSource.Feature.Battery));
        defaults["powerSource"] = { ...BATTERY_DEFAULTS };
      }
      plans.push({
        type: (dev as { with(...b: unknown[]): import("@matter/main").EndpointType }).with(...behaviors),
        member: channelRef(device.logicalDeviceId, i),
        label: `${device.friendlyName} ${booleanLabel(key)}`,
        defaults,
      });
    });

    return plans;
  }

  measurementEndpoint(d: CapabilityAvailabilityDescriptor):
    | { type: import("@matter/main").EndpointType; defaults: Record<string, unknown> }
    | undefined {
    return this.#primaryEndpointType(d);
  }

  measurementProjection(
    canonicalState: CanonicalStateFrame,
    descriptor: CapabilityAvailabilityDescriptor,
    airQualityBucket?: number,
  ): StateProjection {
    return this.#primaryProjection(canonicalState, descriptor, airQualityBucket);
  }

  #primaryEndpointType(d: CapabilityAvailabilityDescriptor, batteryOnBoolean = false):
    | { type: import("@matter/main").EndpointType; defaults: Record<string, unknown> }
    | undefined {
    const composed: unknown[] = [BridgedDeviceBasicInformationServer, ReeveRawServer];
    const defaults: Record<string, unknown> = { ...reeveRawDefaults([]) };

    const hasTemp = hasCapability(d, "sensor.temperature");
    const hasHum = hasCapability(d, "sensor.humidity");
    const hasLux = hasCapability(d, "sensor.illuminance");
    const hasPressure = hasCapability(d, "sensor.pressure");
    const hasOccupancy = hasAny(d, OCCUPANCY_KEYS);
    const hasAirQuality = hasCapability(d, "sensor.airQualityIndex");
    const hasBattery = !batteryOnBoolean && hasBatteryCapability(d);

    const addMeasurements = () => {
      if (hasTemp) {
        composed.push(TemperatureMeasurementServer);
        defaults["temperatureMeasurement"] = { measuredValue: 0 };
      }
      if (hasHum) {
        composed.push(RelativeHumidityMeasurementServer);
        defaults["relativeHumidityMeasurement"] = { measuredValue: 0 };
      }
      if (hasLux) {
        composed.push(IlluminanceMeasurementServer);
        defaults["illuminanceMeasurement"] = { measuredValue: 0 };
      }
      if (hasPressure) {
        composed.push(PressureMeasurementServer);
        defaults["pressureMeasurement"] = { measuredValue: 0 };
      }
      if (hasOccupancy) {
        composed.push(OccupancySensingServer.with(...occupancyFeatures(d)));
        defaults["occupancySensing"] = {
          occupancy: { occupied: false },
          occupancySensorType: OccupancySensing.OccupancySensorType.Pir,
        };
      }
      this.#composeConcentrations(d, composed, defaults);
      this.#composeElectrical(d, composed, defaults);
      if (hasBattery) {
        composed.push(PowerSourceServer.with(PowerSource.Feature.Battery));
        defaults["powerSource"] = { ...BATTERY_DEFAULTS };
      }
    };

    let baseDevice:
      | typeof AirQualitySensorDevice
      | typeof OccupancySensorDevice
      | typeof TemperatureSensorDevice
      | typeof HumiditySensorDevice
      | typeof LightSensorDevice
      | undefined;

    if (hasAirQuality) {
      baseDevice = AirQualitySensorDevice;
      composed.push(
        AirQualityServer.with(
          AirQuality.Feature.Fair,
          AirQuality.Feature.Moderate,
          AirQuality.Feature.VeryPoor,
          AirQuality.Feature.ExtremelyPoor,
        ),
      );
      defaults["airQuality"] = { airQuality: AirQuality.AirQualityEnum.Unknown };
    } else if (hasOccupancy) {
      baseDevice = OccupancySensorDevice;
    } else if (hasTemp) {
      baseDevice = TemperatureSensorDevice;
    } else if (hasHum) {
      baseDevice = HumiditySensorDevice;
    } else if (hasLux) {
      baseDevice = LightSensorDevice;
    } else if (hasPressure || hasAnyMeasurement(d) || hasBattery) {
      baseDevice = TemperatureSensorDevice;
      if (!hasTemp) {
        composed.push(TemperatureMeasurementServer);
        defaults["temperatureMeasurement"] = { measuredValue: 0 };
      }
    } else {
      return undefined;
    }

    addMeasurements();

    const type = (baseDevice as { with(...b: unknown[]): import("@matter/main").EndpointType }).with(...composed);
    return { type, defaults };
  }

  #composeConcentrations(
    d: CapabilityAvailabilityDescriptor,
    composed: unknown[],
    defaults: Record<string, unknown>,
  ): void {
    if (hasCapability(d, "sensor.co2")) {
      composed.push(
        CarbonDioxideConcentrationMeasurementServer.with(
          CarbonDioxideConcentrationMeasurement.Feature.NumericMeasurement,
        ),
      );
      defaults["carbonDioxideConcentrationMeasurement"] = CONCENTRATION_DEFAULT;
    }
    if (hasCapability(d, "sensor.voc")) {
      composed.push(
        TotalVolatileOrganicCompoundsConcentrationMeasurementServer.with(
          TotalVolatileOrganicCompoundsConcentrationMeasurement.Feature.NumericMeasurement,
        ),
      );
      defaults["totalVolatileOrganicCompoundsConcentrationMeasurement"] = CONCENTRATION_DEFAULT;
    }
    if (hasCapability(d, "sensor.pm1")) {
      composed.push(Pm1ConcentrationMeasurementServer.with(Pm1ConcentrationMeasurement.Feature.NumericMeasurement));
      defaults["pm1ConcentrationMeasurement"] = CONCENTRATION_DEFAULT;
    }
    if (hasCapability(d, "sensor.pm25")) {
      composed.push(Pm25ConcentrationMeasurementServer.with(Pm25ConcentrationMeasurement.Feature.NumericMeasurement));
      defaults["pm25ConcentrationMeasurement"] = CONCENTRATION_DEFAULT;
    }
    if (hasCapability(d, "sensor.pm10")) {
      composed.push(Pm10ConcentrationMeasurementServer.with(Pm10ConcentrationMeasurement.Feature.NumericMeasurement));
      defaults["pm10ConcentrationMeasurement"] = CONCENTRATION_DEFAULT;
    }
    if (hasCapability(d, "sensor.formaldehyde")) {
      composed.push(
        FormaldehydeConcentrationMeasurementServer.with(FormaldehydeConcentrationMeasurement.Feature.NumericMeasurement),
      );
      defaults["formaldehydeConcentrationMeasurement"] = CONCENTRATION_DEFAULT;
    }
  }

  #composeElectrical(
    d: CapabilityAvailabilityDescriptor,
    composed: unknown[],
    defaults: Record<string, unknown>,
  ): void {
    const hasPower = ELECTRICAL_POWER_KEYS.some((k) => hasCapability(d, k));
    const hasEnergy = hasCapability(d, ELECTRICAL_ENERGY_KEY);
    if (hasPower) {
      composed.push(
        ElectricalPowerMeasurementServer.with(ElectricalPowerMeasurement.Feature.AlternatingCurrent),
      );
      defaults["electricalPowerMeasurement"] = {
        powerMode: 2,
        numberOfMeasurementTypes: 1,
        accuracy: [ZERO_ACCURACY],
        ranges: [],
        activePower: 0,
        rmsVoltage: 0,
        activeCurrent: 0,
      };
    }
    if (hasEnergy) {
      composed.push(
        ElectricalEnergyMeasurementServer.with(
          ElectricalEnergyMeasurement.Feature.ImportedEnergy,
          ElectricalEnergyMeasurement.Feature.CumulativeEnergy,
        ),
      );
      defaults["electricalEnergyMeasurement"] = {
        accuracy: ZERO_ACCURACY,
        cumulativeEnergyImported: { energy: 0n },
      };
    }
  }

  stateToAttributes(
    member: MemberRef,
    canonicalState: CanonicalStateFrame,
    descriptor: CapabilityAvailabilityDescriptor,
  ): StateProjection {
    if (member.kind === "channel") {
      return this.#booleanProjection(member, canonicalState, descriptor);
    }
    return this.#primaryProjection(canonicalState, descriptor);
  }

  #booleanProjection(
    member: MemberRef,
    canonicalState: CanonicalStateFrame,
    descriptor: CapabilityAvailabilityDescriptor,
  ): StateProjection {
    const booleans = declaredBooleanFanout(descriptor);
    const index = member.index ?? 0;
    const key = booleans[index];
    const b = new StateBuilder();
    if (key === undefined) {
      return b.build();
    }
    const value = readToggle(canonicalState, key);
    if (value !== undefined) {
      const stateValue = key === "sensor.contactOpen" ? !value : value;
      b.cluster("booleanState", "stateValue", stateValue);
    }
    if (index === 0 && batteryRidesTheBoolean(descriptor)) {
      this.#projectBattery(b, canonicalState, descriptor);
    }
    return b.build();
  }

  #projectBattery(b: StateBuilder, canonicalState: CanonicalStateFrame, descriptor: CapabilityAvailabilityDescriptor): void {
    if (hasCapability(descriptor, "sensor.batteryLevel")) {
      const pct = readNumber(canonicalState, "sensor.batteryLevel");
      if (pct !== undefined) {
        b.cluster("powerSource", "batPercentRemaining", batteryPercentToHalfPercent(pct));
      }
    }
    if (hasCapability(descriptor, "sensor.batteryLow")) {
      const low = readToggle(canonicalState, "sensor.batteryLow");
      if (low !== undefined) {
        b.cluster("powerSource", "batChargeLevel", low ? PowerSource.BatChargeLevel.Warning : PowerSource.BatChargeLevel.Ok);
      }
    }
  }

  #primaryProjection(
    canonicalState: CanonicalStateFrame,
    descriptor: CapabilityAvailabilityDescriptor,
    airQualityBucket?: number,
  ): StateProjection {
    const b = new StateBuilder();

    this.#numberCluster(b, canonicalState, descriptor, "sensor.temperature", "temperatureMeasurement", "measuredValue", celsiusToCentidegrees);
    this.#numberCluster(b, canonicalState, descriptor, "sensor.humidity", "relativeHumidityMeasurement", "measuredValue", percentToCentipercent);
    this.#numberCluster(b, canonicalState, descriptor, "sensor.illuminance", "illuminanceMeasurement", "measuredValue", luxToMatter);
    this.#numberCluster(b, canonicalState, descriptor, "sensor.pressure", "pressureMeasurement", "measuredValue", hectopascalToMatterPressure);
    this.#numberCluster(b, canonicalState, descriptor, "sensor.co2", "carbonDioxideConcentrationMeasurement", "measuredValue", (v) => v);
    this.#numberCluster(b, canonicalState, descriptor, "sensor.voc", "totalVolatileOrganicCompoundsConcentrationMeasurement", "measuredValue", (v) => v);
    this.#numberCluster(b, canonicalState, descriptor, "sensor.pm1", "pm1ConcentrationMeasurement", "measuredValue", (v) => v);
    this.#numberCluster(b, canonicalState, descriptor, "sensor.pm25", "pm25ConcentrationMeasurement", "measuredValue", (v) => v);
    this.#numberCluster(b, canonicalState, descriptor, "sensor.pm10", "pm10ConcentrationMeasurement", "measuredValue", (v) => v);
    this.#numberCluster(b, canonicalState, descriptor, "sensor.formaldehyde", "formaldehydeConcentrationMeasurement", "measuredValue", (v) => v);

    projectOccupancy(b, canonicalState, descriptor);
    projectAirQuality(b, canonicalState, descriptor, airQualityBucket);

    if (!batteryRidesTheBoolean(descriptor)) {
      this.#projectBattery(b, canonicalState, descriptor);
    }

    projectElectrical(b, canonicalState, descriptor);
    projectRawNumbers(b, canonicalState, descriptor);

    return b.build();
  }

  #numberCluster(
    b: StateBuilder,
    state: CanonicalStateFrame,
    descriptor: CapabilityAvailabilityDescriptor,
    key: string,
    clusterId: string,
    attr: string,
    transform: (v: number) => number,
  ): void {
    if (!hasCapability(descriptor, key)) {
      return;
    }
    const v = readNumber(state, key);
    if (v !== undefined) {
      b.cluster(clusterId, attr, transform(v));
    }
  }
}

function projectOccupancy(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasAny(descriptor, OCCUPANCY_KEYS)) {
    let occupied: boolean | undefined;
    for (const key of OCCUPANCY_KEYS) {
      const v = readToggle(canonicalState, key);
      if (v !== undefined) {
        occupied = (occupied ?? false) || v;
      }
    }
    if (occupied !== undefined) {
      b.cluster("occupancySensing", "occupancy", { occupied });
    }
  }
}

function projectAirQuality(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
  bucketOverride?: number,
): void {
  if (hasCapability(descriptor, "sensor.airQualityIndex")) {
    const idx = readNumber(canonicalState, "sensor.airQualityIndex");
    const bucket = bucketOverride ?? (idx === undefined ? undefined : airQualityBucket(idx));
    if (bucket !== undefined) {
      b.cluster("airQuality", "airQuality", bucket);
    }
    if (idx !== undefined) {
      b.rawEntry("airQualityIndex", String(idx));
    }
  }
}

function projectElectrical(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "sensor.power")) {
    const v = readNumber(canonicalState, "sensor.power");
    if (v !== undefined) {
      b.cluster("electricalPowerMeasurement", "activePower", scaleToMilliBigInt(v));
    }
  }
  if (hasCapability(descriptor, "sensor.voltage")) {
    const v = readNumber(canonicalState, "sensor.voltage");
    if (v !== undefined) {
      b.cluster("electricalPowerMeasurement", "rmsVoltage", scaleToMilliBigInt(v));
    }
  }
  if (hasCapability(descriptor, "sensor.current")) {
    const v = readNumber(canonicalState, "sensor.current");
    if (v !== undefined) {
      b.cluster("electricalPowerMeasurement", "activeCurrent", scaleToMilliBigInt(v));
    }
  }
  if (hasCapability(descriptor, "sensor.energy")) {
    const v = readNumber(canonicalState, "sensor.energy");
    if (v !== undefined) {
      b.cluster("electricalEnergyMeasurement", "cumulativeEnergyImported", { energy: scaleToMilliBigInt(v) });
    }
  }
}

function projectRawNumbers(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  for (const [key, raw] of [
    ["sensor.soilMoisture", "soilMoisture"],
    ["sensor.noise", "noise"],
    ["sensor.uvIndex", "uvIndex"],
    ["sensor.linkQuality", "linkQuality"],
    ["sensor.flow", "flow"],
    ["sensor.carbonMonoxide", "carbonMonoxide"],
    ["sensor.nitrogenDioxide", "nitrogenDioxide"],
    ["sensor.ozone", "ozone"],
    ["sensor.radon", "radon"],
    ["sensor.energyPrice", "energyPrice"],
  ] as const) {
    if (hasCapability(descriptor, key)) {
      const v = readNumber(canonicalState, key);
      if (v !== undefined) {
        b.rawEntry(raw, String(v));
      }
    }
  }
  if (hasCapability(descriptor, "sensor.energyPriceCurrency")) {
    const currency = readText(canonicalState, "sensor.energyPriceCurrency");
    if (currency !== undefined) {
      b.rawEntry("energyPriceCurrency", currency);
    }
  }
}

function airQualityBucket(index: number): number {
  if (index <= 50) {
    return AirQuality.AirQualityEnum.Good;
  }
  if (index <= 100) {
    return AirQuality.AirQualityEnum.Fair;
  }
  if (index <= 150) {
    return AirQuality.AirQualityEnum.Moderate;
  }
  if (index <= 200) {
    return AirQuality.AirQualityEnum.Poor;
  }
  if (index <= 300) {
    return AirQuality.AirQualityEnum.VeryPoor;
  }
  return AirQuality.AirQualityEnum.ExtremelyPoor;
}

function booleanLabel(key: string): string {
  switch (key) {
    case "sensor.contactOpen":
      return "Contact";
    case "sensor.leakDetected":
      return "Leak";
    case "sensor.rainDetected":
      return "Rain";
    case "sensor.freezeDetected":
      return "Freeze";
    case "sensor.vibrationDetected":
      return "Vibration";
    case "sensor.tamperDetected":
      return "Tamper";
    case "sensor.gasDetected":
      return "Gas";
    default:
      return "Sensor";
  }
}

export const sensorMapper = new SensorMapper();
