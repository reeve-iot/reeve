import { Endpoint } from "@matter/main";
import { Status, StatusResponseError } from "@matter/main/types";
import { FanDevice } from "@matter/main/devices/fan";
import { FanControlServer } from "@matter/main/behaviors/fan-control";
import { FanControl } from "@matter/main/clusters/fan-control";
import { OnOffServer } from "@matter/main/behaviors/on-off";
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
  CanonicalStateFrame,
  hasCapability,
  isControllable,
  readNumber,
  readText,
  readToggle,
  StateBuilder,
} from "./mapperShared.js";
import { ReeveRawServer, reeveRawDefaults } from "./reeveRaw.js";
import { allowedTokensFor, makeModeSelectServer, modeSelectDefaults, tokenToModeIndex } from "./modeSelect.js";

export interface FanKeys {
  readonly isOn: string;
  readonly fanMode: string;
  readonly percent: string;
  readonly oscillating: string;
  readonly direction: string;
  readonly preset: string;
}

export function fanKeysFor(root: string): FanKeys {
  return {
    isOn: `${root}.isOn`,
    fanMode: `${root}.fanMode`,
    percent: `${root}.percent`,
    oscillating: `${root}.oscillating`,
    direction: `${root}.direction`,
    preset: `${root}.presetMode`,
  };
}

const FAN_KEYS = fanKeysFor("fan");

export function fanModeToMatter(token: string | undefined): number | undefined {
  switch (token) {
    case "stopped":
      return FanControl.FanMode.Off;
    case "low":
      return FanControl.FanMode.Low;
    case "medium":
      return FanControl.FanMode.Medium;
    case "high":
      return FanControl.FanMode.High;
    case "auto":
      return FanControl.FanMode.Auto;
    default:
      return undefined;
  }
}

export function matterToFanMode(mode: number): string {
  switch (mode) {
    case FanControl.FanMode.Off:
      return "stopped";
    case FanControl.FanMode.Low:
      return "low";
    case FanControl.FanMode.Medium:
      return "medium";
    case FanControl.FanMode.High:
    case FanControl.FanMode.On:
      return "high";
    case FanControl.FanMode.Auto:
    case FanControl.FanMode.Smart:
      return "auto";
    default:
      return "auto";
  }
}

function directionToMatter(token: string | undefined): number | undefined {
  switch (token) {
    case "forward":
      return FanControl.AirflowDirection.Forward;
    case "reverse":
      return FanControl.AirflowDirection.Reverse;
    default:
      return undefined;
  }
}

export function makeFanOnOffServer(keyIsOn: string): typeof OnOffServer {
  class ReeveFanOnOffServer extends OnOffServer {
    async #publish(value: boolean): Promise<void> {
      const runtime = getEndpointRuntime(this.endpoint.id);
      if (runtime === undefined) {
        return;
      }
      if (!runtime.descriptor.capabilities.some((c) => c.key === keyIsOn && c.controllable)) {
        console.warn("[matter-bridge] bridge.command_rejected_not_controllable", {
          endpoint: this.endpoint.id,
          key: keyIsOn,
        });
        throw new StatusResponseError(`${keyIsOn} is not controllable`, Status.UnsupportedAccess);
      }
      const values: DeviceCommandValue[] = [{ key: keyIsOn, kind: "Toggle", boolValue: value }];
      const accepted = await runtime.translator.publishAndAwait(values);
      if (!accepted) {
        throw new StatusResponseError(`backend rejected ${keyIsOn}`, Status.Failure);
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
  return ReeveFanOnOffServer;
}

const ReeveFanOnOffServer = makeFanOnOffServer(FAN_KEYS.isOn);

export const FanControlAll = FanControlServer.with(
  FanControl.Feature.MultiSpeed,
  FanControl.Feature.Auto,
  FanControl.Feature.Rocking,
  FanControl.Feature.AirflowDirection,
);

const FanPresetModeServer = makeModeSelectServer(FAN_KEYS.preset, "OpenEnum");

export function fanControlDefaults(): Record<string, unknown> {
  return {
    fanMode: FanControl.FanMode.Off,
    fanModeSequence: 2,
    percentSetting: 0,
    percentCurrent: 0,
    speedMax: 100,
    speedSetting: 0,
    speedCurrent: 0,
    rockSupport: { rockLeftRight: true },
    rockSetting: { rockLeftRight: false },
    airflowDirection: FanControl.AirflowDirection.Forward,
  };
}

function projectFanMode(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
  isOn: boolean | undefined,
  keys: FanKeys,
): void {
  if (hasCapability(descriptor, keys.fanMode)) {
    const mode = fanModeToMatter(readText(canonicalState, keys.fanMode));
    if (mode !== undefined && isOn !== false) {
      b.cluster("fanControl", "fanMode", mode);
    }
  }
}

function projectPercentAndMotion(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
  keys: FanKeys,
): void {
  if (hasCapability(descriptor, keys.percent)) {
    const pct = readNumber(canonicalState, keys.percent);
    if (pct !== undefined) {
      const clamped = Math.round(Math.max(0, Math.min(100, pct)));
      b.cluster("fanControl", "percentSetting", clamped);
      b.cluster("fanControl", "percentCurrent", clamped);
    }
  }

  if (hasCapability(descriptor, keys.oscillating)) {
    const osc = readToggle(canonicalState, keys.oscillating);
    if (osc !== undefined) {
      b.cluster("fanControl", "rockSetting", { rockLeftRight: osc });
    }
  }

  if (hasCapability(descriptor, keys.direction)) {
    const dir = directionToMatter(readText(canonicalState, keys.direction));
    if (dir !== undefined) {
      b.cluster("fanControl", "airflowDirection", dir);
    }
  }
}

export function projectFan(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
  keys: FanKeys,
): void {
  const isOn = readToggle(canonicalState, keys.isOn);
  if (isOn !== undefined) {
    b.cluster("onOff", "onOff", isOn);
    if (!isOn) {
      b.cluster("fanControl", "fanMode", FanControl.FanMode.Off);
    }
  }

  projectFanMode(b, canonicalState, descriptor, isOn, keys);
  projectPercentAndMotion(b, canonicalState, descriptor, keys);
  projectPreset(b, canonicalState, descriptor, keys);
}

function projectPreset(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
  keys: FanKeys,
): void {
  if (hasCapability(descriptor, keys.preset)) {
    const preset = readText(canonicalState, keys.preset);
    if (preset !== undefined) {
      const idx = tokenToModeIndex(allowedTokensFor(descriptor, keys.preset), preset);
      if (idx !== undefined) {
        b.cluster("modeSelect", "currentMode", idx);
      }
      b.rawEntry("presetMode", preset);
    }
  }
}

function projectBattery(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "fan.batteryLow")) {
    const low = readToggle(canonicalState, "fan.batteryLow");
    if (low !== undefined) {
      b.cluster("powerSource", "batChargeLevel", low ? PowerSource.BatChargeLevel.Warning : PowerSource.BatChargeLevel.Ok);
    }
  }
}

export class FanMapper implements DeviceMapper {
  readonly deviceType = "Fan" as const;

  matterEndpoints(device: MatterBridgeExposeDevice): readonly EndpointPlan[] {
    const d = device.availabilityDescriptor;
    const hasBattery = hasCapability(d, "fan.batteryLow");
    const hasPreset = hasCapability(d, FAN_KEYS.preset);

    const composed: unknown[] = [FanControlAll, ReeveFanOnOffServer, BridgedDeviceBasicInformationServer, ReeveRawServer];
    const defaults: Record<string, unknown> = {
      ...reeveRawDefaults([]),
      fanControl: fanControlDefaults(),
    };
    if (hasPreset) {
      composed.push(FanPresetModeServer);
      defaults["modeSelect"] = modeSelectDefaults("Preset", allowedTokensFor(d, FAN_KEYS.preset));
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
      };
    }

    const type = FanDevice.with(...(composed as never[]));
    return [{ type, member: singleRef(device.logicalDeviceId), defaults }];
  }

  stateToAttributes(
    _member: MemberRef,
    canonicalState: CanonicalStateFrame,
    descriptor: CapabilityAvailabilityDescriptor,
  ): StateProjection {
    const b = new StateBuilder();

    projectFan(b, canonicalState, descriptor, FAN_KEYS);
    projectBattery(b, canonicalState, descriptor);

    return b.build();
  }

  wireCommands(ctx: CommandWiringContext): void {
    wireFanCommands(ctx, FAN_KEYS);
  }
}

export function wireFanCommands(ctx: CommandWiringContext, keys: FanKeys): void {
  const endpoint = ctx.endpoint as Endpoint;
  const events = endpoint.events as Record<string, Record<string, { on(cb: (v: unknown) => void): void } | undefined>>;

  if (hasCapability(ctx.descriptor, keys.percent)) {
    events["fanControl"]?.["percentSetting$Changed"]?.on((value) => {
      const pct = value as number | null;
      if (pct === null) {
        return;
      }
      if (ctx.isEcho("fanControl", "percentSetting", pct)) {
        return;
      }
      if (isControllable(ctx.descriptor, keys.percent)) {
        ctx.publishOptimistic([{ key: keys.percent, kind: "Number", numberValue: pct }]);
      } else if (isControllable(ctx.descriptor, keys.fanMode)) {
        ctx.publishOptimistic([{ key: keys.fanMode, kind: "Enum", tokenValue: snapPercentToMode(pct) }]);
      } else {
        gateLog(ctx, keys.percent);
      }
    });
  }

  if (hasCapability(ctx.descriptor, keys.fanMode)) {
    events["fanControl"]?.["fanMode$Changed"]?.on((value) => {
      const mode = value as number | null;
      if (mode === null) {
        return;
      }
      if (ctx.isEcho("fanControl", "fanMode", mode)) {
        return;
      }
      if (!gate(ctx, keys.fanMode)) {
        return;
      }
      ctx.publishOptimistic([{ key: keys.fanMode, kind: "Enum", tokenValue: matterToFanMode(mode) }]);
    });
  }

  if (hasCapability(ctx.descriptor, keys.oscillating)) {
    events["fanControl"]?.["rockSetting$Changed"]?.on((value) => {
      const rock = value as { rockLeftRight?: boolean; rockUpDown?: boolean; rockRound?: boolean } | null;
      if (rock === null) {
        return;
      }
      const on = Boolean(rock.rockLeftRight || rock.rockUpDown || rock.rockRound);
      if (ctx.isEcho("fanControl", "rockSetting", value)) {
        return;
      }
      if (!gate(ctx, keys.oscillating)) {
        return;
      }
      ctx.publishOptimistic([{ key: keys.oscillating, kind: "Toggle", boolValue: on }]);
    });
  }

  if (hasCapability(ctx.descriptor, keys.direction)) {
    events["fanControl"]?.["airflowDirection$Changed"]?.on((value) => {
      const dir = value as number | null;
      if (dir === null) {
        return;
      }
      if (ctx.isEcho("fanControl", "airflowDirection", dir)) {
        return;
      }
      if (!gate(ctx, keys.direction)) {
        return;
      }
      ctx.publishOptimistic([
        { key: keys.direction, kind: "Enum", tokenValue: dir === FanControl.AirflowDirection.Reverse ? "reverse" : "forward" },
      ]);
    });
  }
}

function snapPercentToMode(percent: number): string {
  if (percent <= 0) {
    return "stopped";
  }
  if (percent <= 33) {
    return "low";
  }
  if (percent <= 66) {
    return "medium";
  }
  return "high";
}

function gate(ctx: CommandWiringContext, key: string): boolean {
  if (isControllable(ctx.descriptor, key)) {
    return true;
  }
  gateLog(ctx, key);
  return false;
}

function gateLog(ctx: CommandWiringContext, key: string): void {
  console.warn("[matter-bridge] bridge.command_rejected_not_controllable", {
    endpoint: (ctx.endpoint as Endpoint).id,
    key,
  });
}

export const fanMapper = new FanMapper();
