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

const KEY_IS_ON = "fan.isOn";
const KEY_FAN_MODE = "fan.fanMode";
const KEY_PERCENT = "fan.percent";
const KEY_OSCILLATING = "fan.oscillating";
const KEY_DIRECTION = "fan.direction";
const KEY_PRESET = "fan.presetMode";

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

class ReeveFanOnOffServer extends OnOffServer {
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
      throw new StatusResponseError("fan.isOn is not controllable", Status.UnsupportedAccess);
    }
    const values: DeviceCommandValue[] = [{ key: KEY_IS_ON, kind: "Toggle", boolValue: value }];
    const accepted = await runtime.translator.publishAndAwait(values);
    if (!accepted) {
      throw new StatusResponseError("backend rejected fan.isOn", Status.Failure);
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

const FanControlAll = FanControlServer.with(
  FanControl.Feature.MultiSpeed,
  FanControl.Feature.Auto,
  FanControl.Feature.Rocking,
  FanControl.Feature.AirflowDirection,
);

const FanPresetModeServer = makeModeSelectServer(KEY_PRESET, "OpenEnum");

function projectFanMode(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
  isOn: boolean | undefined,
): void {
  if (hasCapability(descriptor, KEY_FAN_MODE)) {
    const mode = fanModeToMatter(readText(canonicalState, KEY_FAN_MODE));
    if (mode !== undefined && isOn !== false) {
      b.cluster("fanControl", "fanMode", mode);
    }
  }
}

function projectPercentAndMotion(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, KEY_PERCENT)) {
    const pct = readNumber(canonicalState, KEY_PERCENT);
    if (pct !== undefined) {
      const clamped = Math.round(Math.max(0, Math.min(100, pct)));
      b.cluster("fanControl", "percentSetting", clamped);
      b.cluster("fanControl", "percentCurrent", clamped);
    }
  }

  if (hasCapability(descriptor, KEY_OSCILLATING)) {
    const osc = readToggle(canonicalState, KEY_OSCILLATING);
    if (osc !== undefined) {
      b.cluster("fanControl", "rockSetting", { rockLeftRight: osc });
    }
  }

  if (hasCapability(descriptor, KEY_DIRECTION)) {
    const dir = directionToMatter(readText(canonicalState, KEY_DIRECTION));
    if (dir !== undefined) {
      b.cluster("fanControl", "airflowDirection", dir);
    }
  }
}

function projectPresetAndBattery(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, KEY_PRESET)) {
    const preset = readText(canonicalState, KEY_PRESET);
    if (preset !== undefined) {
      const idx = tokenToModeIndex(allowedTokensFor(descriptor, KEY_PRESET), preset);
      if (idx !== undefined) {
        b.cluster("modeSelect", "currentMode", idx);
      }
      b.rawEntry("presetMode", preset);
    }
  }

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
    const hasPreset = hasCapability(d, KEY_PRESET);

    const composed: unknown[] = [FanControlAll, ReeveFanOnOffServer, BridgedDeviceBasicInformationServer, ReeveRawServer];
    const defaults: Record<string, unknown> = {
      ...reeveRawDefaults([]),
      fanControl: {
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
      },
    };
    if (hasPreset) {
      composed.push(FanPresetModeServer);
      defaults["modeSelect"] = modeSelectDefaults("Preset", allowedTokensFor(d, KEY_PRESET));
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

    const isOn = readToggle(canonicalState, KEY_IS_ON);
    if (isOn !== undefined) {
      b.cluster("onOff", "onOff", isOn);
      if (!isOn) {
        b.cluster("fanControl", "fanMode", FanControl.FanMode.Off);
      }
    }

    projectFanMode(b, canonicalState, descriptor, isOn);
    projectPercentAndMotion(b, canonicalState, descriptor);
    projectPresetAndBattery(b, canonicalState, descriptor);

    return b.build();
  }

  wireCommands(ctx: CommandWiringContext): void {
    const endpoint = ctx.endpoint as Endpoint;
    const events = endpoint.events as Record<string, Record<string, { on(cb: (v: unknown) => void): void } | undefined>>;

    if (hasCapability(ctx.descriptor, KEY_PERCENT)) {
      events["fanControl"]?.["percentSetting$Changed"]?.on((value) => {
        const pct = value as number | null;
        if (pct === null) {
          return;
        }
        if (ctx.isEcho("fanControl", "percentSetting", pct)) {
          return;
        }
        if (isControllable(ctx.descriptor, KEY_PERCENT)) {
          ctx.publishOptimistic([{ key: KEY_PERCENT, kind: "Number", numberValue: pct }]);
        } else if (isControllable(ctx.descriptor, KEY_FAN_MODE)) {
          ctx.publishOptimistic([{ key: KEY_FAN_MODE, kind: "Enum", tokenValue: snapPercentToMode(pct) }]);
        } else {
          gateLog(ctx, KEY_PERCENT);
        }
      });
    }

    if (hasCapability(ctx.descriptor, KEY_FAN_MODE)) {
      events["fanControl"]?.["fanMode$Changed"]?.on((value) => {
        const mode = value as number | null;
        if (mode === null) {
          return;
        }
        if (ctx.isEcho("fanControl", "fanMode", mode)) {
          return;
        }
        if (!gate(ctx, KEY_FAN_MODE)) {
          return;
        }
        ctx.publishOptimistic([{ key: KEY_FAN_MODE, kind: "Enum", tokenValue: matterToFanMode(mode) }]);
      });
    }

    if (hasCapability(ctx.descriptor, KEY_OSCILLATING)) {
      events["fanControl"]?.["rockSetting$Changed"]?.on((value) => {
        const rock = value as { rockLeftRight?: boolean; rockUpDown?: boolean; rockRound?: boolean } | null;
        if (rock === null) {
          return;
        }
        const on = Boolean(rock.rockLeftRight || rock.rockUpDown || rock.rockRound);
        if (ctx.isEcho("fanControl", "rockSetting", value)) {
          return;
        }
        if (!gate(ctx, KEY_OSCILLATING)) {
          return;
        }
        ctx.publishOptimistic([{ key: KEY_OSCILLATING, kind: "Toggle", boolValue: on }]);
      });
    }

    if (hasCapability(ctx.descriptor, KEY_DIRECTION)) {
      events["fanControl"]?.["airflowDirection$Changed"]?.on((value) => {
        const dir = value as number | null;
        if (dir === null) {
          return;
        }
        if (ctx.isEcho("fanControl", "airflowDirection", dir)) {
          return;
        }
        if (!gate(ctx, KEY_DIRECTION)) {
          return;
        }
        ctx.publishOptimistic([
          { key: KEY_DIRECTION, kind: "Enum", tokenValue: dir === FanControl.AirflowDirection.Reverse ? "reverse" : "forward" },
        ]);
      });
    }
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
