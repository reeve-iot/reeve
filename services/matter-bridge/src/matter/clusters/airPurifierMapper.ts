import { Status, StatusResponseError } from "@matter/main/types";
import { AirPurifierDevice } from "@matter/main/devices/air-purifier";
import { BridgedDeviceBasicInformationServer } from "@matter/main/behaviors/bridged-device-basic-information";
import { HepaFilterMonitoringServer } from "@matter/main/behaviors/hepa-filter-monitoring";
import { HepaFilterMonitoring } from "@matter/main/clusters/hepa-filter-monitoring";
import { ActivatedCarbonFilterMonitoringServer } from "@matter/main/behaviors/activated-carbon-filter-monitoring";
import { ActivatedCarbonFilterMonitoring } from "@matter/main/clusters/activated-carbon-filter-monitoring";
import { ResourceMonitoring } from "@matter/main/clusters/resource-monitoring";
import { AirQuality } from "@matter/main/clusters/air-quality";

import type {
  CanonicalCapabilityStateValue,
  CapabilityAvailabilityDescriptor,
  DeviceCommandValue,
  MatterBridgeExposeDevice,
} from "../../protocol/index.js";
import type { CommandWiringContext, DeviceMapper, EndpointPlan, StateProjection } from "../DeviceMapper.js";
import { getEndpointRuntime } from "../EndpointRuntime.js";
import { channelRef, singleRef, type MemberRef } from "../identifiers.js";
import {
  CanonicalStateFrame,
  hasCapability,
  isControllable,
  readNumber,
  readText,
  StateBuilder,
} from "./mapperShared.js";
import { ReeveRawServer, reeveRawDefaults } from "./reeveRaw.js";
import {
  fanControlDefaults,
  FanControlAll,
  fanKeysFor,
  makeFanOnOffServer,
  projectFan,
  wireFanCommands,
} from "./fanMapper.js";
import { allowedTokensFor, makeModeSelectServer, modeSelectDefaults } from "./modeSelect.js";
import { sensorMapper } from "./sensorMapper.js";

const FAN_KEYS = fanKeysFor("airpurifier");
const KEY_COMMAND = "airpurifier.command";
const KEY_AIR_QUALITY = "airpurifier.airQuality";
const TOKEN_RESET_HEPA = "reset_hepa_filter";
const TOKEN_RESET_CARBON = "reset_carbon_filter";

const READING_KEYS = [
  "temperature",
  "humidity",
  "co2",
  "voc",
  "pm1",
  "pm25",
  "pm10",
  "formaldehyde",
  "airQualityIndex",
] as const;

const CONCENTRATION_KEYS: ReadonlySet<string> = new Set([
  "sensor.co2",
  "sensor.voc",
  "sensor.pm1",
  "sensor.pm25",
  "sensor.pm10",
  "sensor.formaldehyde",
]);

interface FilterKeys {
  readonly life: string;
  readonly change: string;
  readonly resetToken: string;
  readonly cluster: "hepaFilterMonitoring" | "activatedCarbonFilterMonitoring";
}

const HEPA: FilterKeys = {
  life: "airpurifier.hepaFilterLife",
  change: "airpurifier.hepaFilterChange",
  resetToken: TOKEN_RESET_HEPA,
  cluster: "hepaFilterMonitoring",
};

const CARBON: FilterKeys = {
  life: "airpurifier.carbonFilterLife",
  change: "airpurifier.carbonFilterChange",
  resetToken: TOKEN_RESET_CARBON,
  cluster: "activatedCarbonFilterMonitoring",
};

const AIR_QUALITY_BY_TOKEN: Readonly<Record<string, number>> = {
  good: AirQuality.AirQualityEnum.Good,
  fair: AirQuality.AirQualityEnum.Fair,
  moderate: AirQuality.AirQualityEnum.Moderate,
  poor: AirQuality.AirQualityEnum.Poor,
  very_poor: AirQuality.AirQualityEnum.VeryPoor,
  extremely_poor: AirQuality.AirQualityEnum.ExtremelyPoor,
};

const CHANGE_INDICATION_BY_TOKEN: Readonly<Record<string, number>> = {
  ok: ResourceMonitoring.ChangeIndication.Ok,
  warning: ResourceMonitoring.ChangeIndication.Warning,
  critical: ResourceMonitoring.ChangeIndication.Critical,
};

function declaresReset(descriptor: CapabilityAvailabilityDescriptor, token: string): boolean {
  return hasCapability(descriptor, KEY_COMMAND) && allowedTokensFor(descriptor, KEY_COMMAND).includes(token);
}

function hasFilter(descriptor: CapabilityAvailabilityDescriptor, filter: FilterKeys): boolean {
  return (
    hasCapability(descriptor, filter.life) ||
    hasCapability(descriptor, filter.change) ||
    declaresReset(descriptor, filter.resetToken)
  );
}

async function publishFilterReset(endpointId: string, token: string): Promise<void> {
  const runtime = getEndpointRuntime(endpointId);
  if (runtime === undefined) {
    return;
  }
  if (!isControllable(runtime.descriptor, KEY_COMMAND) || !declaresReset(runtime.descriptor, token)) {
    console.warn("[matter-bridge] bridge.command_rejected_not_controllable", {
      endpoint: endpointId,
      key: KEY_COMMAND,
    });
    throw new StatusResponseError(`${KEY_COMMAND} does not declare ${token}`, Status.UnsupportedAccess);
  }
  const values: DeviceCommandValue[] = [{ key: KEY_COMMAND, kind: "Enum", tokenValue: token }];
  const accepted = await runtime.translator.publishAndAwait(values);
  if (!accepted) {
    throw new StatusResponseError(`backend rejected ${KEY_COMMAND}`, Status.Failure);
  }
}

function filterFeatures<F>(descriptor: CapabilityAvailabilityDescriptor, filter: FilterKeys, condition: F, warning: F): F[] {
  const features: F[] = [];
  if (hasCapability(descriptor, filter.life)) {
    features.push(condition);
  }
  if (hasCapability(descriptor, filter.change)) {
    features.push(warning);
  }
  return features;
}

function hepaServer(descriptor: CapabilityAvailabilityDescriptor): typeof HepaFilterMonitoringServer {
  const features = filterFeatures(
    descriptor,
    HEPA,
    HepaFilterMonitoring.Feature.Condition,
    HepaFilterMonitoring.Feature.Warning,
  );
  const plain = HepaFilterMonitoringServer.with(...(features as never[]));
  if (!declaresReset(descriptor, TOKEN_RESET_HEPA)) {
    return plain as unknown as typeof HepaFilterMonitoringServer;
  }
  class ReeveHepaFilterServer extends plain {
    override async resetCondition(): Promise<void> {
      await publishFilterReset(this.endpoint.id, TOKEN_RESET_HEPA);
    }
  }
  return ReeveHepaFilterServer as unknown as typeof HepaFilterMonitoringServer;
}

function carbonServer(descriptor: CapabilityAvailabilityDescriptor): typeof ActivatedCarbonFilterMonitoringServer {
  const features = filterFeatures(
    descriptor,
    CARBON,
    ActivatedCarbonFilterMonitoring.Feature.Condition,
    ActivatedCarbonFilterMonitoring.Feature.Warning,
  );
  const plain = ActivatedCarbonFilterMonitoringServer.with(...(features as never[]));
  if (!declaresReset(descriptor, TOKEN_RESET_CARBON)) {
    return plain as unknown as typeof ActivatedCarbonFilterMonitoringServer;
  }
  class ReeveCarbonFilterServer extends plain {
    override async resetCondition(): Promise<void> {
      await publishFilterReset(this.endpoint.id, TOKEN_RESET_CARBON);
    }
  }
  return ReeveCarbonFilterServer as unknown as typeof ActivatedCarbonFilterMonitoringServer;
}

function filterDefaults(descriptor: CapabilityAvailabilityDescriptor, filter: FilterKeys): Record<string, unknown> {
  const defaults: Record<string, unknown> = { changeIndication: ResourceMonitoring.ChangeIndication.Ok };
  if (hasCapability(descriptor, filter.life)) {
    defaults["condition"] = 100;
    defaults["degradationDirection"] = ResourceMonitoring.DegradationDirection.Down;
  }
  return defaults;
}

function projectFilter(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
  filter: FilterKeys,
): void {
  if (hasCapability(descriptor, filter.life)) {
    const life = readNumber(canonicalState, filter.life);
    if (life !== undefined) {
      b.cluster(filter.cluster, "condition", Math.round(Math.max(0, Math.min(100, life))));
    }
  }
  if (hasCapability(descriptor, filter.change)) {
    const indication = CHANGE_INDICATION_BY_TOKEN[readText(canonicalState, filter.change) ?? ""];
    if (indication !== undefined) {
      b.cluster(filter.cluster, "changeIndication", indication);
    }
  } else if (hasCapability(descriptor, filter.life)) {
    const life = readNumber(canonicalState, filter.life);
    if (life !== undefined) {
      b.cluster(
        filter.cluster,
        "changeIndication",
        life <= 0 ? ResourceMonitoring.ChangeIndication.Critical : ResourceMonitoring.ChangeIndication.Ok,
      );
    }
  }
}

function readingsDescriptor(descriptor: CapabilityAvailabilityDescriptor): CapabilityAvailabilityDescriptor {
  const capabilities = descriptor.capabilities
    .filter((c) => READING_KEYS.some((r) => c.key === `airpurifier.${r}`))
    .map((c) => ({ ...c, key: c.key.replace("airpurifier.", "sensor.") }));
  const airQuality = descriptor.capabilities.find((c) => c.key === KEY_AIR_QUALITY);
  const concentration = capabilities.find((c) => CONCENTRATION_KEYS.has(c.key));
  const airQualityBase = airQuality ?? concentration;
  if (airQualityBase !== undefined && !capabilities.some((c) => c.key === "sensor.airQualityIndex")) {
    capabilities.push({ ...airQualityBase, key: "sensor.airQualityIndex" });
  }
  return { deviceType: "Sensor", capabilities };
}

function readingsState(canonicalState: CanonicalStateFrame): Record<string, CanonicalCapabilityStateValue | null> {
  const state: Record<string, CanonicalCapabilityStateValue | null> = {};
  for (const reading of READING_KEYS) {
    const value = canonicalState[`airpurifier.${reading}`];
    if (value !== undefined) {
      state[`sensor.${reading}`] = value;
    }
  }
  return state;
}

const PurifierPresetModeServer = makeModeSelectServer(FAN_KEYS.preset, "OpenEnum");
const PurifierOnOffServer = makeFanOnOffServer(FAN_KEYS.isOn);

export class AirPurifierMapper implements DeviceMapper {
  readonly deviceType = "AirPurifier" as const;

  matterEndpoints(device: MatterBridgeExposeDevice): readonly EndpointPlan[] {
    const d = device.availabilityDescriptor;
    const composed: unknown[] = [FanControlAll, PurifierOnOffServer, BridgedDeviceBasicInformationServer, ReeveRawServer];
    const defaults: Record<string, unknown> = {
      ...reeveRawDefaults([]),
      fanControl: fanControlDefaults(),
    };
    if (hasCapability(d, FAN_KEYS.preset)) {
      composed.push(PurifierPresetModeServer);
      defaults["modeSelect"] = modeSelectDefaults("Preset", allowedTokensFor(d, FAN_KEYS.preset));
    }
    if (hasFilter(d, HEPA)) {
      composed.push(hepaServer(d));
      defaults[HEPA.cluster] = filterDefaults(d, HEPA);
    }
    if (hasFilter(d, CARBON)) {
      composed.push(carbonServer(d));
      defaults[CARBON.cluster] = filterDefaults(d, CARBON);
    }

    const plans: EndpointPlan[] = [
      { type: AirPurifierDevice.with(...(composed as never[])), member: singleRef(device.logicalDeviceId), defaults },
    ];

    const readings = readingsDescriptor(d);
    const measurement = sensorMapper.measurementEndpoint(readings);
    if (measurement !== undefined) {
      plans.push({
        type: measurement.type,
        member: channelRef(device.logicalDeviceId, 0),
        label: `${device.friendlyName} ${hasCapability(readings, "sensor.airQualityIndex") ? "Air quality" : "Readings"}`,
        defaults: measurement.defaults,
      });
    }
    return plans;
  }

  stateToAttributes(
    member: MemberRef,
    canonicalState: CanonicalStateFrame,
    descriptor: CapabilityAvailabilityDescriptor,
  ): StateProjection {
    if (member.kind === "channel") {
      const token = hasCapability(descriptor, KEY_AIR_QUALITY) ? readText(canonicalState, KEY_AIR_QUALITY) : undefined;
      return sensorMapper.measurementProjection(
        readingsState(canonicalState),
        readingsDescriptor(descriptor),
        token === undefined ? undefined : AIR_QUALITY_BY_TOKEN[token],
      );
    }

    const b = new StateBuilder();
    projectFan(b, canonicalState, descriptor, FAN_KEYS);
    projectFilter(b, canonicalState, descriptor, HEPA);
    projectFilter(b, canonicalState, descriptor, CARBON);
    return b.build();
  }

  wireCommands(ctx: CommandWiringContext): void {
    if (ctx.member.kind !== "single") {
      return;
    }
    wireFanCommands(ctx, FAN_KEYS);
  }
}

export const airPurifierMapper = new AirPurifierMapper();
