import { Endpoint } from "@matter/main";
import { Status, StatusResponseError } from "@matter/main/types";
import { ThermostatDevice } from "@matter/main/devices/thermostat";
import { RoomAirConditionerDevice } from "@matter/main/devices/room-air-conditioner";
import { ThermostatServer } from "@matter/main/behaviors/thermostat";
import { Thermostat } from "@matter/main/clusters/thermostat";
import { OnOffServer } from "@matter/main/behaviors/on-off";
import { OnOff } from "@matter/main/clusters/on-off";
import { FanControlServer } from "@matter/main/behaviors/fan-control";
import { FanControl } from "@matter/main/clusters/fan-control";
import { RelativeHumidityMeasurementServer } from "@matter/main/behaviors/relative-humidity-measurement";
import { BridgedDeviceBasicInformationServer } from "@matter/main/behaviors/bridged-device-basic-information";
import { PowerSourceServer } from "@matter/main/behaviors/power-source";
import { PowerSource } from "@matter/main/clusters/power-source";

import type {
  CapabilityAvailabilityDescriptor,
  DeviceCommandValue,
  MatterBridgeExposeDevice,
} from "../../protocol/index.js";
import type {
  CommandWiringContext,
  DeviceMapper,
  EndpointPlan,
  StateProjection,
} from "../DeviceMapper.js";
import { getEndpointRuntime } from "../EndpointRuntime.js";
import { singleRef, type MemberRef } from "../identifiers.js";
import {
  batteryPercentToHalfPercent,
  celsiusToCentidegrees,
  celsiusToDecidegrees,
  centidegreesToCelsius,
  percentToCentipercent,
} from "../valueKinds.js";
import { ReeveRawServer, reeveRawDefaults } from "./reeveRaw.js";
import { fanModeToMatter, matterToFanMode } from "./fanMapper.js";
import { allowedTokensFor } from "./modeSelect.js";
import { CanonicalStateFrame, hasCapability, isControllable, readNumber, readText, readToggle, StateBuilder } from "./mapperShared.js";

const KEY_MODE = "climate.mode";
const KEY_HEAT_SP = "climate.heatingSetpoint";
const KEY_COOL_SP = "climate.coolingSetpoint";
const KEY_TARGET_SP = "climate.targetTemperature";
const KEY_FAN_MODE = "climate.fanMode";
const DEFAULT_HEATING_SETPOINT = 2100;
const DEFAULT_COOLING_SETPOINT = 2500;
const MIN_SETPOINT_DEAD_BAND = 20;

function applied(projection: StateProjection, attributeName: string): number | undefined {
  const entry = projection.applied.findLast((a) => a.clusterId === "thermostat" && a.attributeName === attributeName);
  return typeof entry?.value === "number" ? entry.value : undefined;
}

const MODE_OFF = "system_off";

function isRoomAirConditioner(descriptor: CapabilityAvailabilityDescriptor): boolean {
  return hasCapability(descriptor, KEY_FAN_MODE);
}

const lastRunningMode = new Map<string, string>();

export function clearClimateEndpointRuntime(endpointId: string): void {
  lastRunningMode.delete(endpointId);
}

export function rememberClimateRunningMode(endpointId: string, mode: string): void {
  lastRunningMode.set(endpointId, mode);
}

const ON_MODE_PREFERENCE: readonly string[] = ["cool", "heat", "auto", "dry", "fan_only"];

export function resumeModeToken(
  endpointId: string,
  descriptor: CapabilityAvailabilityDescriptor,
): string {
  const remembered = lastRunningMode.get(endpointId);
  if (remembered !== undefined) {
    return remembered;
  }
  const allowed = allowedTokensFor(descriptor, KEY_MODE);
  if (allowed.length === 0) {
    return "cool";
  }
  return ON_MODE_PREFERENCE.find((token) => allowed.includes(token)) ?? "cool";
}

const RAW_NUMBER_KEYS: ReadonlyArray<[string, string]> = [
  ["climate.targetHumidity", "targetHumidity"],
  ["climate.ecoTemperature", "ecoTemperature"],
  ["climate.comfortTemperature", "comfortTemperature"],
  ["climate.awayPresetTemperature", "awayPresetTemperature"],
  ["climate.boostTime", "boostTime"],
  ["climate.awayPresetDays", "awayPresetDays"],
];
const RAW_TEXT_KEYS: ReadonlyArray<[string, string]> = [
  ["climate.preset", "preset"],
  ["climate.workdaysSchedule", "workdaysSchedule"],
  ["climate.holidaysSchedule", "holidaysSchedule"],
  ["climate.awayMode", "awayMode"],
  ["climate.autoLock", "autoLock"],
  ["climate.windowDetection", "windowDetection"],
  ["climate.week", "week"],
  ["climate.swingMode", "swingMode"],
  ["climate.swingHorizontalMode", "swingHorizontalMode"],
];

export function climateModeToSystemMode(token: string | undefined): number | undefined {
  switch (token) {
    case "system_off":
      return Thermostat.SystemMode.Off;
    case "heat":
      return Thermostat.SystemMode.Heat;
    case "cool":
      return Thermostat.SystemMode.Cool;
    case "auto":
      return Thermostat.SystemMode.Auto;
    case "dry":
      return Thermostat.SystemMode.Dry;
    case "fan_only":
      return Thermostat.SystemMode.FanOnly;
    default:
      return undefined;
  }
}

const CLIMATE_FAN_SPEED_RANK: readonly string[] = ["low", "medium", "high", "turbo"];

const CLIMATE_FAN_STOP_TOKEN = "stopped";

const CLIMATE_FAN_LADDER_FALLBACK: readonly string[] = ["low", "medium", "high"];

export function climateFanSpeedLadder(allowedTokens: readonly string[]): readonly string[] {
  if (allowedTokens.length === 0) {
    return CLIMATE_FAN_LADDER_FALLBACK;
  }
  return CLIMATE_FAN_SPEED_RANK.filter((token) => allowedTokens.includes(token));
}

export function percentToClimateFanToken(
  allowedTokens: readonly string[],
  percent: number,
): string | undefined {
  if (percent <= 0) {
    return allowedTokens.includes(CLIMATE_FAN_STOP_TOKEN) ? CLIMATE_FAN_STOP_TOKEN : undefined;
  }
  const ladder = climateFanSpeedLadder(allowedTokens);
  if (ladder.length === 0) {
    return undefined;
  }
  const bucket = Math.ceil((Math.min(percent, 100) * ladder.length) / 100) - 1;
  return ladder[Math.max(0, Math.min(ladder.length - 1, bucket))];
}

export function climateFanTokenToPercent(
  allowedTokens: readonly string[],
  token: string | undefined,
): number | undefined {
  if (token === undefined) {
    return undefined;
  }
  if (token === CLIMATE_FAN_STOP_TOKEN) {
    return allowedTokens.includes(CLIMATE_FAN_STOP_TOKEN) ? 0 : undefined;
  }
  const ladder = climateFanSpeedLadder(allowedTokens);
  const index = ladder.indexOf(token);
  if (index < 0) {
    return undefined;
  }
  return Math.floor(((index + 1) * 100) / ladder.length);
}

export function systemModeToClimateMode(mode: number): string {
  switch (mode) {
    case Thermostat.SystemMode.Off:
      return "system_off";
    case Thermostat.SystemMode.Heat:
    case Thermostat.SystemMode.EmergencyHeat:
      return "heat";
    case Thermostat.SystemMode.Cool:
    case Thermostat.SystemMode.Precooling:
      return "cool";
    case Thermostat.SystemMode.Auto:
      return "auto";
    case Thermostat.SystemMode.Dry:
      return "dry";
    case Thermostat.SystemMode.FanOnly:
      return "fan_only";
    default:
      return "auto";
  }
}

class ReeveThermostatServer extends ThermostatServer.with(
  Thermostat.Feature.Heating,
  Thermostat.Feature.Cooling,
  Thermostat.Feature.AutoMode,
) {
  async #publishAndAwait(values: DeviceCommandValue[], gateKey: string): Promise<void> {
    const runtime = getEndpointRuntime(this.endpoint.id);
    if (runtime === undefined) {
      return;
    }
    if (!runtime.descriptor.capabilities.some((c) => c.key === gateKey && c.controllable)) {
      console.warn("[matter-bridge] bridge.command_rejected_not_controllable", {
        endpoint: this.endpoint.id,
        key: gateKey,
      });
      throw new StatusResponseError(`${gateKey} is not controllable`, Status.UnsupportedAccess);
    }
    const accepted = await runtime.translator.publishAndAwait(values);
    if (!accepted) {
      throw new StatusResponseError(`backend rejected ${gateKey}`, Status.Failure);
    }
  }

  override async setpointRaiseLower(request: { mode: number; amount: number }): Promise<void> {
    const systemMode = this.state.systemMode as number;
    const isCooling = systemMode === Thermostat.SystemMode.Cool;
    const currentCenti = isCooling
      ? (this.state.occupiedCoolingSetpoint as number)
      : (this.state.occupiedHeatingSetpoint as number);
    const nextCenti = currentCenti + request.amount * 10;
    const key = isCooling ? KEY_COOL_SP : KEY_HEAT_SP;
    const gateKey = hasCapability(this.#descriptor(), key) ? key : KEY_TARGET_SP;
    await this.#publishAndAwait(
      [{ key: gateKey, kind: "Number", numberValue: centidegreesToCelsius(nextCenti) }],
      gateKey,
    );
    await super.setpointRaiseLower(request);
  }

  #descriptor(): CapabilityAvailabilityDescriptor {
    return (
      getEndpointRuntime(this.endpoint.id)?.descriptor ?? { deviceType: "Climate", capabilities: [] }
    );
  }
}

class ReeveAcOnOffServer extends OnOffServer.with(OnOff.Feature.DeadFrontBehavior) {
  async #publishMode(token: string): Promise<void> {
    const runtime = getEndpointRuntime(this.endpoint.id);
    if (runtime === undefined) {
      return;
    }
    if (!isControllable(runtime.descriptor, KEY_MODE)) {
      console.warn("[matter-bridge] bridge.command_rejected_not_controllable", {
        endpoint: this.endpoint.id,
        key: KEY_MODE,
      });
      throw new StatusResponseError(`${KEY_MODE} is not controllable`, Status.UnsupportedAccess);
    }
    const accepted = await runtime.translator.publishAndAwait([
      { key: KEY_MODE, kind: "Enum", tokenValue: token },
    ]);
    if (!accepted) {
      throw new StatusResponseError(`backend rejected ${KEY_MODE}`, Status.Failure);
    }
  }

  override async on(): Promise<void> {
    const descriptor = getEndpointRuntime(this.endpoint.id)?.descriptor;
    if (descriptor !== undefined) {
      await this.#publishMode(resumeModeToken(this.endpoint.id, descriptor));
    }
    await super.on();
  }

  override async off(): Promise<void> {
    await this.#publishMode(MODE_OFF);
    await super.off();
  }
}

function projectTargetSetpoint(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, KEY_TARGET_SP)) {
    const target = readNumber(canonicalState, KEY_TARGET_SP);
    if (target !== undefined) {
      const mode = readText(canonicalState, KEY_MODE);
      const attr = mode === "cool" ? "occupiedCoolingSetpoint" : "occupiedHeatingSetpoint";
      b.cluster("thermostat", attr, celsiusToCentidegrees(target));
    }
  }
}

function projectMode(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, KEY_MODE)) {
    const modeToken = readText(canonicalState, KEY_MODE);
    const sysMode = climateModeToSystemMode(modeToken);
    if (sysMode !== undefined) {
      b.cluster("thermostat", "systemMode", sysMode);
      if (isRoomAirConditioner(descriptor)) {
        b.cluster("onOff", "onOff", modeToken !== MODE_OFF);
      }
    }
  }
}

function projectRunningState(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "climate.runningState")) {
    const running = readText(canonicalState, "climate.runningState");
    const bits = runningStateToBits(running);
    if (bits !== undefined) {
      b.cluster("thermostat", "thermostatRunningState", bits);
    } else if (running !== undefined) {
      b.rawEntry("runningState", running);
    }
  }
}

function projectFanMode(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, KEY_FAN_MODE)) {
    const token = readText(canonicalState, KEY_FAN_MODE);
    const fanMode = fanModeToMatter(token);
    if (fanMode !== undefined) {
      b.cluster("fanControl", "fanMode", fanMode);
    }
    if (token === "turbo") {
      b.cluster("fanControl", "fanMode", FanControl.FanMode.High);
      b.rawEntry("fanMode", "turbo");
    }
    const percent = climateFanTokenToPercent(allowedTokensFor(descriptor, KEY_FAN_MODE), token);
    if (percent !== undefined) {
      b.cluster("fanControl", "percentSetting", percent);
      b.cluster("fanControl", "percentCurrent", percent);
    }
  }
}

function projectHumidityAndCalibration(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "climate.currentHumidity")) {
    const humidity = readNumber(canonicalState, "climate.currentHumidity");
    if (humidity !== undefined) {
      b.cluster("relativeHumidityMeasurement", "measuredValue", percentToCentipercent(humidity));
    }
  }

  if (hasCapability(descriptor, "climate.childLock")) {
    const lock = readText(canonicalState, "climate.childLock");
    if (lock !== undefined) {
      b.rawEntry("childLock", lock);
    }
  }

  if (hasCapability(descriptor, "climate.localTemperatureCalibration")) {
    const cal = readNumber(canonicalState, "climate.localTemperatureCalibration");
    if (cal !== undefined) {
      b.cluster("thermostat", "localTemperatureCalibration", celsiusToDecidegrees(cal));
    }
  }

  if (hasCapability(descriptor, "climate.position")) {
    const pos = readNumber(canonicalState, "climate.position");
    if (pos !== undefined) {
      b.cluster("thermostat", "piHeatingDemand", Math.round(Math.max(0, Math.min(100, pos))));
    }
  }
}

function projectBattery(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "climate.batteryLevel")) {
    const pct = readNumber(canonicalState, "climate.batteryLevel");
    if (pct !== undefined) {
      b.cluster("powerSource", "batPercentRemaining", batteryPercentToHalfPercent(pct));
    }
  }
  if (hasCapability(descriptor, "climate.batteryLow")) {
    const low = readToggle(canonicalState, "climate.batteryLow");
    if (low !== undefined) {
      b.cluster("powerSource", "batChargeLevel", low ? PowerSource.BatChargeLevel.Warning : PowerSource.BatChargeLevel.Ok);
    }
  }
}

function projectRawEntries(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  for (const [key, raw] of RAW_NUMBER_KEYS) {
    if (hasCapability(descriptor, key)) {
      const v = readNumber(canonicalState, key);
      if (v !== undefined) {
        b.rawEntry(raw, String(v));
      }
    }
  }
  for (const [key, raw] of RAW_TEXT_KEYS) {
    if (hasCapability(descriptor, key)) {
      const v = readText(canonicalState, key);
      if (v !== undefined) {
        b.rawEntry(raw, v);
      }
    }
  }
}

export class ClimateMapper implements DeviceMapper {
  readonly deviceType = "Climate" as const;

  matterEndpoints(device: MatterBridgeExposeDevice): readonly EndpointPlan[] {
    const d = device.availabilityDescriptor;
    const hasHumidity = hasCapability(d, "climate.currentHumidity");
    const hasFan = hasCapability(d, "climate.fanMode");
    const hasBattery = hasCapability(d, "climate.batteryLevel") || hasCapability(d, "climate.batteryLow");

    const composed: unknown[] = [ReeveThermostatServer, BridgedDeviceBasicInformationServer, ReeveRawServer];
    const member = singleRef(device.logicalDeviceId);
    const seed = this.stateToAttributes(member, device.canonicalState ?? {}, d);
    const deadBand = MIN_SETPOINT_DEAD_BAND * 10;
    const seededCooling = applied(seed, "occupiedCoolingSetpoint");
    const seededHeating = applied(seed, "occupiedHeatingSetpoint");
    const defaults: Record<string, unknown> = {
      ...reeveRawDefaults([]),
      thermostat: {
        localTemperature: 2000,
        systemMode: Thermostat.SystemMode.Off,
        controlSequenceOfOperation: 4,
        occupiedHeatingSetpoint: Math.min(DEFAULT_HEATING_SETPOINT, (seededCooling ?? Infinity) - deadBand),
        occupiedCoolingSetpoint: Math.max(DEFAULT_COOLING_SETPOINT, (seededHeating ?? -Infinity) + deadBand),
        absMinHeatSetpointLimit: 700,
        absMaxHeatSetpointLimit: 3000,
        absMinCoolSetpointLimit: 1600,
        absMaxCoolSetpointLimit: 3200,
        minHeatSetpointLimit: 700,
        maxHeatSetpointLimit: 3000,
        minCoolSetpointLimit: 1600,
        maxCoolSetpointLimit: 3200,
        minSetpointDeadBand: MIN_SETPOINT_DEAD_BAND,
        thermostatRunningState: {},
      },
    };
    if (hasHumidity) {
      composed.push(RelativeHumidityMeasurementServer);
      defaults["relativeHumidityMeasurement"] = { measuredValue: 0 };
    }
    if (hasFan) {
      composed.push(ReeveAcOnOffServer);
      defaults["onOff"] = { onOff: false };
      composed.push(FanControlServer.with(FanControl.Feature.MultiSpeed, FanControl.Feature.Auto));
      defaults["fanControl"] = {
        fanMode: FanControl.FanMode.Auto,
        fanModeSequence: 2,
        percentSetting: 0,
        percentCurrent: 0,
        speedMax: 100,
        speedSetting: 0,
        speedCurrent: 0,
      };
    }
    if (hasBattery) {
      composed.push(PowerSourceServer.with(PowerSource.Feature.Battery));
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

    const type = hasFan
      ? RoomAirConditionerDevice.with(...(composed as never[]))
      : ThermostatDevice.with(...(composed as never[]));
    return [{ type, member, defaults }];
  }

  stateToAttributes(
    _member: MemberRef,
    canonicalState: CanonicalStateFrame,
    descriptor: CapabilityAvailabilityDescriptor,
  ): StateProjection {
    const b = new StateBuilder();

    this.#temp(b, canonicalState, descriptor, "climate.currentTemperature", "localTemperature");
    this.#temp(b, canonicalState, descriptor, KEY_HEAT_SP, "occupiedHeatingSetpoint");
    this.#temp(b, canonicalState, descriptor, KEY_COOL_SP, "occupiedCoolingSetpoint");
    this.#temp(b, canonicalState, descriptor, "climate.setpointMin", "absMinHeatSetpointLimit");
    this.#temp(b, canonicalState, descriptor, "climate.setpointMax", "absMaxCoolSetpointLimit");

    projectTargetSetpoint(b, canonicalState, descriptor);
    projectMode(b, canonicalState, descriptor);
    projectRunningState(b, canonicalState, descriptor);
    projectFanMode(b, canonicalState, descriptor);
    projectHumidityAndCalibration(b, canonicalState, descriptor);
    projectBattery(b, canonicalState, descriptor);
    projectRawEntries(b, canonicalState, descriptor);

    return b.build();
  }

  #temp(
    b: StateBuilder,
    state: CanonicalStateFrame,
    descriptor: CapabilityAvailabilityDescriptor,
    key: string,
    attr: string,
  ): void {
    if (!hasCapability(descriptor, key)) {
      return;
    }
    const v = readNumber(state, key);
    if (v !== undefined) {
      b.cluster("thermostat", attr, celsiusToCentidegrees(v));
    }
  }

  wireCommands(ctx: CommandWiringContext): void {
    const endpoint = ctx.endpoint as Endpoint;
    const events = endpoint.events as Record<string, Record<string, { on(cb: (v: unknown) => void): void } | undefined>>;

    if (hasCapability(ctx.descriptor, KEY_MODE)) {
      events["thermostat"]?.["systemMode$Changed"]?.on((value) => {
        const mode = value as number | null;
        if (mode === null) {
          return;
        }
        if (mode !== Thermostat.SystemMode.Off) {
          lastRunningMode.set(endpoint.id, systemModeToClimateMode(mode));
        }
        if (ctx.isEcho("thermostat", "systemMode", mode)) {
          return;
        }
        if (!isControllable(ctx.descriptor, KEY_MODE)) {
          gateLog(ctx, KEY_MODE);
          return;
        }
        ctx.publishOptimistic([{ key: KEY_MODE, kind: "Enum", tokenValue: systemModeToClimateMode(mode) }]);
      });
    }

    this.#wireSetpoint(ctx, events, "occupiedHeatingSetpoint", KEY_HEAT_SP);
    this.#wireSetpoint(ctx, events, "occupiedCoolingSetpoint", KEY_COOL_SP);

    if (hasCapability(ctx.descriptor, KEY_FAN_MODE)) {
      events["fanControl"]?.["fanMode$Changed"]?.on((value) => {
        const mode = value as number | null;
        if (mode === null) {
          return;
        }
        if (ctx.isEcho("fanControl", "fanMode", mode)) {
          return;
        }
        if (!isControllable(ctx.descriptor, KEY_FAN_MODE)) {
          gateLog(ctx, KEY_FAN_MODE);
          return;
        }
        ctx.publishOptimistic([{ key: KEY_FAN_MODE, kind: "Enum", tokenValue: matterToFanMode(mode) }]);
      });

      events["fanControl"]?.["percentSetting$Changed"]?.on((value) => {
        const percent = value as number | null;
        if (percent === null) {
          return;
        }
        if (ctx.isEcho("fanControl", "percentSetting", percent)) {
          return;
        }
        if (!isControllable(ctx.descriptor, KEY_FAN_MODE)) {
          gateLog(ctx, KEY_FAN_MODE);
          return;
        }
        const allowedTokens = allowedTokensFor(ctx.descriptor, KEY_FAN_MODE);
        const token = percentToClimateFanToken(allowedTokens, percent);
        if (token === undefined) {
          console.warn("[matter-bridge] bridge.fan_percent_not_expressible", {
            endpoint: endpoint.id,
            key: KEY_FAN_MODE,
            percent,
            allowedTokens,
          });
          return;
        }
        ctx.publishOptimistic([{ key: KEY_FAN_MODE, kind: "Enum", tokenValue: token }]);
      });
    }
  }

  #wireSetpoint(
    ctx: CommandWiringContext,
    events: Record<string, Record<string, { on(cb: (v: unknown) => void): void } | undefined>>,
    attr: string,
    key: string,
  ): void {
    const explicit = hasCapability(ctx.descriptor, key);
    const singleSetpoint = !explicit && hasCapability(ctx.descriptor, KEY_TARGET_SP);
    if (!explicit && !singleSetpoint) {
      return;
    }
    events["thermostat"]?.[`${attr}$Changed`]?.on((value) => {
      const centi = value as number | null;
      if (centi === null) {
        return;
      }
      if (ctx.isEcho("thermostat", attr, centi)) {
        return;
      }
      if (singleSetpoint && attr !== modeSelectedSetpointAttribute(ctx.endpoint as Endpoint)) {
        return;
      }
      const targetKey = explicit ? key : KEY_TARGET_SP;
      if (!isControllable(ctx.descriptor, targetKey)) {
        gateLog(ctx, targetKey);
        return;
      }
      ctx.publishOptimistic([{ key: targetKey, kind: "Number", numberValue: centidegreesToCelsius(centi) }]);
    });
  }
}

function modeSelectedSetpointAttribute(endpoint: Endpoint): string {
  const systemMode = (endpoint.state as unknown as { thermostat?: { systemMode?: number } }).thermostat?.systemMode;
  return systemMode === Thermostat.SystemMode.Cool ? "occupiedCoolingSetpoint" : "occupiedHeatingSetpoint";
}

function runningStateToBits(token: string | undefined): Record<string, boolean> | undefined {
  switch (token) {
    case "heat":
      return { heat: true };
    case "cool":
      return { cool: true };
    case "fan":
      return { fan: true };
    case "idle":
      return {};
    default:
      return undefined;
  }
}

function gateLog(ctx: CommandWiringContext, key: string): void {
  console.warn("[matter-bridge] bridge.command_rejected_not_controllable", {
    endpoint: (ctx.endpoint as Endpoint).id,
    key,
  });
}

export const climateMapper = new ClimateMapper();
