import { ModeSelectServer } from "@matter/main/behaviors/mode-select";
import { BooleanStateServer } from "@matter/main/behaviors/boolean-state";
import { PowerSourceServer } from "@matter/main/behaviors/power-source";
import { PowerSource } from "@matter/main/clusters/power-source";
import { BridgedNodeEndpoint } from "@matter/main/endpoints/bridged-node";

import type { CapabilityAvailabilityDescriptor, MatterBridgeExposeDevice } from "../../protocol/index.js";
import type {
  DeviceMapper,
  EndpointPlan,
  StateProjection,
} from "../DeviceMapper.js";
import { getEndpointRuntime } from "../EndpointRuntime.js";
import { ReeveRawServer, reeveRawDefaults } from "./reeveRaw.js";
import { singleRef, type MemberRef } from "../identifiers.js";
import { CanonicalStateFrame, hasCapability, readText, readToggle, StateBuilder } from "./mapperShared.js";
import { supportedModesFromTokens } from "./modeSelect.js";

const KEY_STATE = "alarmcontrolpanel.state";

const TRANSITIONAL_TOKENS = new Set(["pending", "arming", "disarming"]);
const TRIGGERED_TOKEN = "triggered";

function isArmTarget(token: string): boolean {
  return !TRANSITIONAL_TOKENS.has(token) && token !== TRIGGERED_TOKEN;
}

export function armTargets(descriptor: CapabilityAvailabilityDescriptor): string[] {
  const tokens = descriptor.capabilities.find((c) => c.key === KEY_STATE)?.allowedTokens ?? [];
  return tokens.filter(isArmTarget);
}

function nearestArmIndex(targets: readonly string[], token: string): number {
  if (token === "disarming") {
    return Math.max(targets.indexOf("disarmed"), 0);
  }
  if (token === "arming" || token === "pending") {
    const armed = targets.findIndex((t) => t.startsWith("armed"));
    if (armed >= 0) {
      return armed;
    }
    return Math.max(targets.indexOf("disarmed"), 0);
  }
  return -1;
}

class ReeveAlarmModeSelectServer extends ModeSelectServer {
  override changeToMode(request: { newMode: number }): void {
    super.changeToMode(request);
    const runtime = getEndpointRuntime(this.endpoint.id);
    if (runtime === undefined) {
      return;
    }
    const targets = armTargets(runtime.descriptor);
    const token = targets[request.newMode];
    if (token === undefined) {
      return;
    }
    if (!runtime.descriptor.capabilities.some((c) => c.key === KEY_STATE && c.controllable)) {
      console.warn("[matter-bridge] bridge.command_rejected_not_controllable", { endpoint: this.endpoint.id, key: KEY_STATE });
      return;
    }
    runtime.translator.publishOptimistic([{ key: KEY_STATE, kind: "Enum", tokenValue: token }]);
  }
}

function projectState(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, KEY_STATE)) {
    const state = readText(canonicalState, KEY_STATE);
    if (state !== undefined) {
      const targets = armTargets(descriptor);
      const triggered = state === TRIGGERED_TOKEN;
      b.cluster("booleanState", "stateValue", triggered);

      if (TRANSITIONAL_TOKENS.has(state)) {
        const idx = nearestArmIndex(targets, state);
        if (idx >= 0) {
          b.cluster("modeSelect", "currentMode", idx);
        }
        b.rawEntry("transition", state);
      } else if (!triggered) {
        const idx = targets.indexOf(state);
        if (idx >= 0) {
          b.cluster("modeSelect", "currentMode", idx);
        }
      }
    }
  }
}

function projectBattery(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "alarmcontrolpanel.batteryLow")) {
    const low = readToggle(canonicalState, "alarmcontrolpanel.batteryLow");
    if (low !== undefined) {
      b.cluster("powerSource", "batChargeLevel", low ? PowerSource.BatChargeLevel.Warning : PowerSource.BatChargeLevel.Ok);
    }
  }
}

export class AlarmControlPanelMapper implements DeviceMapper {
  readonly deviceType = "AlarmControlPanel" as const;

  matterEndpoints(device: MatterBridgeExposeDevice): readonly EndpointPlan[] {
    const d = device.availabilityDescriptor;
    const targets = armTargets(d);
    const hasBattery = hasCapability(d, "alarmcontrolpanel.batteryLow");

    const composed: unknown[] = [ReeveAlarmModeSelectServer, BooleanStateServer, ReeveRawServer];
    const defaults: Record<string, unknown> = {
      ...reeveRawDefaults([]),
      modeSelect: {
        description: "Alarm",
        supportedModes: supportedModesFromTokens(targets.length > 0 ? targets : ["disarmed"]),
        currentMode: 0,
      },
      booleanState: { stateValue: false },
    };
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

    const type = BridgedNodeEndpoint.with(...(composed as never[]));
    return [{ type, member: singleRef(device.logicalDeviceId), defaults }];
  }

  stateToAttributes(
    _member: MemberRef,
    canonicalState: CanonicalStateFrame,
    descriptor: CapabilityAvailabilityDescriptor,
  ): StateProjection {
    const b = new StateBuilder();

    projectState(b, canonicalState, descriptor);
    projectBattery(b, canonicalState, descriptor);

    return b.build();
  }
}

export const alarmControlPanelMapper = new AlarmControlPanelMapper();
