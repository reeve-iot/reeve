import { Endpoint } from "@matter/main";
import { WaterHeaterManagementServer } from "@matter/main/behaviors/water-heater-management";
import { WaterHeaterManagement } from "@matter/main/clusters/water-heater-management";
import { WaterHeaterModeServer } from "@matter/main/behaviors/water-heater-mode";
import { WaterHeaterMode } from "@matter/main/clusters/water-heater-mode";
import { ModeBase } from "@matter/main/clusters/mode-base";
import { ThermostatServer } from "@matter/main/behaviors/thermostat";
import { Thermostat } from "@matter/main/clusters/thermostat";
import { ThermostatDevice } from "@matter/main/devices/thermostat";
import { WaterHeaterDevice } from "@matter/main/devices/water-heater";
import { BridgedDeviceBasicInformationServer } from "@matter/main/behaviors/bridged-device-basic-information";

import type {
  CapabilityAvailabilityDescriptor,
  DeviceCommandValue,
  MatterBridgeExposeDevice,
} from "../../protocol/index.js";
import type {
  CommandWiringContext,
  DeviceMapper,
  EndpointPlan,
  MapperContext,
  StateProjection,
} from "../DeviceMapper.js";
import { DEFAULT_MAPPER_CONTEXT } from "../DeviceMapper.js";
import { getEndpointRuntime } from "../EndpointRuntime.js";
import { ReeveRawServer, reeveRawDefaults } from "./reeveRaw.js";
import { channelRef, singleRef, type MemberRef } from "../identifiers.js";
import { celsiusToCentidegrees, centidegreesToCelsius } from "../valueKinds.js";
import { CanonicalStateFrame, hasCapability, isControllable, readNumber, readText, readToggle, StateBuilder } from "./mapperShared.js";

const KEY_TARGET_TEMP = "waterheater.targetTemperature";
const KEY_MODE = "waterheater.mode";

const WH_BASE_MODES = [
  { label: "Off", mode: 0, modeTags: [{ value: WaterHeaterMode.ModeTag.Off }] },
  { label: "Manual", mode: 1, modeTags: [{ value: WaterHeaterMode.ModeTag.Manual }] },
];
const WH_TOKEN_OFFSET = WH_BASE_MODES.length;

function instanceTokens(tokens: readonly string[]): string[] {
  return tokens.filter((t) => t !== "off" && t !== "manual");
}

function waterHeaterModeOptions(tokens: readonly string[]): Array<{ label: string; mode: number; modeTags: Array<{ value: number }> }> {
  return [
    ...WH_BASE_MODES,
    ...instanceTokens(tokens).map((token, index) => ({
      label: token,
      mode: WH_TOKEN_OFFSET + index,
      modeTags: [{ value: WaterHeaterMode.ModeTag.Auto }],
    })),
  ];
}

function modeIndexFor(tokens: readonly string[], token: string): number {
  if (token === "off") {
    return 0;
  }
  if (token === "manual") {
    return 1;
  }
  const idx = instanceTokens(tokens).indexOf(token);
  return idx >= 0 ? WH_TOKEN_OFFSET + idx : -1;
}

function tokenForModeIndex(tokens: readonly string[], modeIndex: number): string | undefined {
  if (modeIndex === 0) {
    return "off";
  }
  if (modeIndex === 1) {
    return "manual";
  }
  return instanceTokens(tokens)[modeIndex - WH_TOKEN_OFFSET];
}

class ReeveWaterHeaterManagementServer extends WaterHeaterManagementServer {
  override boost(_request: unknown): void {
    this.#applyBoost(true);
  }

  override cancelBoost(): void {
    this.#applyBoost(false);
  }

  #applyBoost(active: boolean): void {
    this.state.boostState = active
      ? WaterHeaterManagement.BoostState.Active
      : WaterHeaterManagement.BoostState.Inactive;
    const runtime = getEndpointRuntime(this.endpoint.id);
    if (runtime === undefined) {
      return;
    }
    if (!runtime.descriptor.capabilities.some((c) => c.key === "waterheater.isOn" && c.controllable)) {
      console.warn("[matter-bridge] bridge.command_rejected_not_controllable", {
        endpoint: this.endpoint.id,
        key: "waterheater.isOn",
      });
      return;
    }
    runtime.translator.publishOptimistic([{ key: "waterheater.isOn", kind: "Toggle", boolValue: active }]);
  }
}

class ReeveWaterHeaterModeServer extends WaterHeaterModeServer {
  override async changeToMode(request: { newMode: number }): Promise<ModeBase.ChangeToModeResponse> {
    const response = await super.changeToMode(request);
    const runtime = getEndpointRuntime(this.endpoint.id);
    if (runtime === undefined) {
      return response;
    }
    const tokens = runtime.descriptor.capabilities.find((c) => c.key === KEY_MODE)?.allowedTokens ?? [];
    const token = tokenForModeIndex(tokens, request.newMode);
    if (token === undefined) {
      return response;
    }
    if (!runtime.descriptor.capabilities.some((c) => c.key === KEY_MODE && c.controllable)) {
      console.warn("[matter-bridge] bridge.command_rejected_not_controllable", {
        endpoint: this.endpoint.id,
        key: KEY_MODE,
      });
      return response;
    }
    runtime.translator.publishOptimistic([{ key: KEY_MODE, kind: "OpenEnum", textValue: token }]);
    return response;
  }
}

const ThermostatHeating = ThermostatServer.with(Thermostat.Feature.Heating);

const THERMOSTAT_DEFAULTS = {
  localTemperature: 5000,
  systemMode: Thermostat.SystemMode.Heat,
  controlSequenceOfOperation: 2,
  occupiedHeatingSetpoint: 5500,
  absMinHeatSetpointLimit: 2000,
  absMaxHeatSetpointLimit: 8000,
  minHeatSetpointLimit: 2000,
  maxHeatSetpointLimit: 8000,
};

function projectTemperatures(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "waterheater.currentTemperature")) {
    const cur = readNumber(canonicalState, "waterheater.currentTemperature");
    if (cur !== undefined) {
      b.cluster("thermostat", "localTemperature", celsiusToCentidegrees(cur));
    }
  }
  if (hasCapability(descriptor, KEY_TARGET_TEMP)) {
    const target = readNumber(canonicalState, KEY_TARGET_TEMP);
    if (target !== undefined) {
      b.cluster("thermostat", "occupiedHeatingSetpoint", celsiusToCentidegrees(target));
    }
  }
}

function projectBoostState(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "waterheater.isOn")) {
    const isOn = readToggle(canonicalState, "waterheater.isOn");
    if (isOn !== undefined) {
      b.cluster("waterHeaterManagement", "boostState", isOn ? WaterHeaterManagement.BoostState.Active : WaterHeaterManagement.BoostState.Inactive);
      b.cluster("thermostat", "systemMode", isOn ? Thermostat.SystemMode.Heat : Thermostat.SystemMode.Off);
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
      const tokens = descriptor.capabilities.find((c) => c.key === KEY_MODE)?.allowedTokens ?? [];
      const idx = modeIndexFor(tokens, mode);
      if (idx >= 0) {
        b.cluster("waterHeaterMode", "currentMode", idx);
      }
      b.rawEntry("mode", mode);
    }
  }
}

function projectAwayMode(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "waterheater.awayMode")) {
    const away = readToggle(canonicalState, "waterheater.awayMode");
    if (away !== undefined) {
      b.rawEntry("awayMode", away ? "on" : "off");
    }
  }
}

function projectBoost(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "waterheater.boost")) {
    const boost = readToggle(canonicalState, "waterheater.boost");
    if (boost !== undefined) {
      b.rawEntry("boost", boost ? "on" : "off");
    }
  }
  if (hasCapability(descriptor, "waterheater.boostDuration")) {
    const duration = readNumber(canonicalState, "waterheater.boostDuration");
    if (duration !== undefined) {
      b.rawEntry("boostDuration", String(duration));
    }
  }
}

export class WaterHeaterMapper implements DeviceMapper {
  readonly deviceType = "WaterHeater" as const;

  matterEndpoints(device: MatterBridgeExposeDevice, ctx: MapperContext = DEFAULT_MAPPER_CONTEXT): readonly EndpointPlan[] {
    const d = device.availabilityDescriptor;
    const modeTokens = d.capabilities.find((c) => c.key === KEY_MODE)?.allowedTokens ?? [];

    const nativeType = WaterHeaterDevice.with(
      ReeveWaterHeaterManagementServer,
      ThermostatHeating,
      ReeveWaterHeaterModeServer,
      BridgedDeviceBasicInformationServer,
      ReeveRawServer,
    );
    const nativeDefaults: Record<string, unknown> = {
      ...reeveRawDefaults([]),
      thermostat: THERMOSTAT_DEFAULTS,
      waterHeaterManagement: {
        heaterTypes: { immersionElement1: true },
        heatDemand: {},
        boostState: WaterHeaterManagement.BoostState.Inactive,
      },
      waterHeaterMode: {
        supportedModes: waterHeaterModeOptions(modeTokens),
        currentMode: 0,
      },
    };

    const plans: EndpointPlan[] = [
      { type: nativeType, member: singleRef(device.logicalDeviceId), defaults: nativeDefaults },
    ];

    if (ctx.config.composeLcdFallback) {
      const fallbackType = ThermostatDevice.with(ThermostatHeating, BridgedDeviceBasicInformationServer);
      plans.push({
        type: fallbackType,
        member: channelRef(device.logicalDeviceId, 0),
        label: `${device.friendlyName} (thermostat)`,
        defaults: { thermostat: THERMOSTAT_DEFAULTS },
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
    const isFallback = member.kind === "channel";

    projectTemperatures(b, canonicalState, descriptor);

    if (isFallback) {
      return b.build();
    }

    projectBoostState(b, canonicalState, descriptor);
    projectMode(b, canonicalState, descriptor);
    projectAwayMode(b, canonicalState, descriptor);
    projectBoost(b, canonicalState, descriptor);

    return b.build();
  }

  wireCommands(ctx: CommandWiringContext): void {
    const endpoint = ctx.endpoint as Endpoint;
    const events = endpoint.events as Record<string, Record<string, { on(cb: (v: unknown) => void): void } | undefined>>;

    if (hasCapability(ctx.descriptor, KEY_TARGET_TEMP)) {
      events["thermostat"]?.["occupiedHeatingSetpoint$Changed"]?.on((value) => {
        const centi = value as number | null;
        if (centi === null) {
          return;
        }
        if (ctx.isEcho("thermostat", "occupiedHeatingSetpoint", centi)) {
          return;
        }
        if (!isControllable(ctx.descriptor, KEY_TARGET_TEMP)) {
          console.warn("[matter-bridge] bridge.command_rejected_not_controllable", {
            endpoint: endpoint.id,
            key: KEY_TARGET_TEMP,
          });
          return;
        }
        const values: DeviceCommandValue[] = [{ key: KEY_TARGET_TEMP, kind: "Number", numberValue: centidegreesToCelsius(centi) }];
        ctx.publishOptimistic(values);
      });
    }
  }
}

export const waterHeaterMapper = new WaterHeaterMapper();
