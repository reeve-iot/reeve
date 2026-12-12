import { Status, StatusResponseError } from "@matter/main/types";
import { ValveConfigurationAndControlServer } from "@matter/main/behaviors/valve-configuration-and-control";
import { ValveConfigurationAndControl } from "@matter/main/clusters/valve-configuration-and-control";
import { WaterValveDevice } from "@matter/main/devices/water-valve";
import { OnOffServer } from "@matter/main/behaviors/on-off";
import { OnOff } from "@matter/main/clusters/on-off";
import { OnOffPlugInUnitDevice } from "@matter/main/devices/on-off-plug-in-unit";
import { BridgedDeviceBasicInformationServer } from "@matter/main/behaviors/bridged-device-basic-information";
import { PowerSourceServer } from "@matter/main/behaviors/power-source";
import { PowerSource } from "@matter/main/clusters/power-source";

import type {
  CapabilityAvailabilityDescriptor,
  DeviceCommandValue,
  MatterBridgeExposeDevice,
} from "../../protocol/index.js";
import type {
  DeviceMapper,
  EndpointPlan,
  MapperContext,
  StateProjection,
} from "../DeviceMapper.js";
import { DEFAULT_MAPPER_CONTEXT } from "../DeviceMapper.js";
import { getEndpointRuntime } from "../EndpointRuntime.js";
import { channelRef, singleRef, type MemberRef } from "../identifiers.js";
import { CanonicalStateFrame, hasCapability, readNumber, readText, readToggle, StateBuilder } from "./mapperShared.js";

const KEY_IS_OPEN = "valve.isOpen";
const KEY_POSITION = "valve.position";

function valveStateToMatter(token: string | undefined): ValveConfigurationAndControl.ValveState | undefined {
  switch (token) {
    case "opening":
    case "closing":
      return ValveConfigurationAndControl.ValveState.Transitioning;
    case "stopped":
      return ValveConfigurationAndControl.ValveState.Open;
    default:
      return undefined;
  }
}

class ReeveValveServer extends ValveConfigurationAndControlServer.with(ValveConfigurationAndControl.Feature.Level) {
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

  override async open(request?: { openDuration?: number | null; targetLevel?: number }): Promise<void> {
    const targetLevel = request?.targetLevel;
    if (targetLevel !== undefined && this.#has(KEY_POSITION)) {
      await this.#publishAndAwait(
        [
          { key: KEY_IS_OPEN, kind: "Toggle", boolValue: true },
          { key: KEY_POSITION, kind: "Number", numberValue: Math.max(0, Math.min(100, targetLevel)) },
        ],
        this.#has(KEY_POSITION) ? KEY_POSITION : KEY_IS_OPEN,
      );
    } else {
      await this.#publishAndAwait([{ key: KEY_IS_OPEN, kind: "Toggle", boolValue: true }], KEY_IS_OPEN);
    }
    await super.open(request as never);
  }

  override async close(): Promise<void> {
    await this.#publishAndAwait([{ key: KEY_IS_OPEN, kind: "Toggle", boolValue: false }], KEY_IS_OPEN);
    await super.close();
  }

  #has(key: string): boolean {
    return getEndpointRuntime(this.endpoint.id)?.descriptor.capabilities.some((c) => c.key === key) ?? false;
  }
}

class ReeveValveOnOffServer extends OnOffServer.with(OnOff.Feature.Lighting) {
  async #publish(value: boolean): Promise<void> {
    const runtime = getEndpointRuntime(this.endpoint.id);
    if (runtime === undefined) {
      return;
    }
    if (!runtime.descriptor.capabilities.some((c) => c.key === KEY_IS_OPEN && c.controllable)) {
      console.warn("[matter-bridge] bridge.command_rejected_not_controllable", {
        endpoint: this.endpoint.id,
        key: KEY_IS_OPEN,
      });
      throw new StatusResponseError("valve.isOpen is not controllable", Status.UnsupportedAccess);
    }
    const accepted = await runtime.translator.publishAndAwait([{ key: KEY_IS_OPEN, kind: "Toggle", boolValue: value }]);
    if (!accepted) {
      throw new StatusResponseError("backend rejected valve.isOpen", Status.Failure);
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

function projectOpenAndState(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  const isOpen = readToggle(canonicalState, KEY_IS_OPEN);
  if (isOpen !== undefined && hasCapability(descriptor, KEY_IS_OPEN)) {
    const state = isOpen ? ValveConfigurationAndControl.ValveState.Open : ValveConfigurationAndControl.ValveState.Closed;
    b.cluster("valveConfigurationAndControl", "currentState", state);
    b.cluster("valveConfigurationAndControl", "targetState", state);
  }

  if (hasCapability(descriptor, "valve.state")) {
    const transitional = valveStateToMatter(readText(canonicalState, "valve.state"));
    if (transitional !== undefined) {
      b.cluster("valveConfigurationAndControl", "currentState", transitional);
    }
  }
}

function projectPositionAndBattery(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, KEY_POSITION)) {
    const pos = readNumber(canonicalState, KEY_POSITION);
    if (pos !== undefined) {
      const level = Math.round(Math.max(0, Math.min(100, pos)));
      b.cluster("valveConfigurationAndControl", "currentLevel", level);
      b.cluster("valveConfigurationAndControl", "targetLevel", level);
    }
  }

  if (hasCapability(descriptor, "valve.batteryLow")) {
    const low = readToggle(canonicalState, "valve.batteryLow");
    if (low !== undefined) {
      b.cluster("powerSource", "batChargeLevel", low ? PowerSource.BatChargeLevel.Warning : PowerSource.BatChargeLevel.Ok);
    }
  }
}

export class ValveMapper implements DeviceMapper {
  readonly deviceType = "Valve" as const;

  matterEndpoints(device: MatterBridgeExposeDevice, ctx: MapperContext = DEFAULT_MAPPER_CONTEXT): readonly EndpointPlan[] {
    const d = device.availabilityDescriptor;
    const hasBattery = hasCapability(d, "valve.batteryLow");

    const composed: unknown[] = [ReeveValveServer, BridgedDeviceBasicInformationServer];
    const defaults: Record<string, unknown> = {
      valveConfigurationAndControl: {
        currentState: ValveConfigurationAndControl.ValveState.Closed,
        targetState: ValveConfigurationAndControl.ValveState.Closed,
        currentLevel: 0,
        targetLevel: 0,
      },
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

    const type = WaterValveDevice.with(...(composed as never[]));
    const plans: EndpointPlan[] = [{ type, member: singleRef(device.logicalDeviceId), defaults }];

    if (ctx.config.composeLcdFallback) {
      const onOffType = OnOffPlugInUnitDevice.with(ReeveValveOnOffServer, BridgedDeviceBasicInformationServer);
      plans.push({
        type: onOffType,
        member: channelRef(device.logicalDeviceId, 0),
        label: `${device.friendlyName} (switch)`,
        defaults: { onOff: { onOff: false } },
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

    if (member.kind === "channel") {
      const isOpen = readToggle(canonicalState, KEY_IS_OPEN);
      if (isOpen !== undefined) {
        b.cluster("onOff", "onOff", isOpen);
      }
      return b.build();
    }

    projectOpenAndState(b, canonicalState, descriptor);
    projectPositionAndBattery(b, canonicalState, descriptor);

    return b.build();
  }
}

export const valveMapper = new ValveMapper();
