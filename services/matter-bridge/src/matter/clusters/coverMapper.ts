import type { MaybePromise } from "@matter/main";
import { Status, StatusResponseError } from "@matter/main/types";
import { WindowCoveringServer } from "@matter/main/behaviors/window-covering";
import { WindowCovering } from "@matter/main/clusters/window-covering";
import { WindowCoveringDevice } from "@matter/main/devices/window-covering";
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
  StateProjection,
} from "../DeviceMapper.js";
import { getEndpointRuntime } from "../EndpointRuntime.js";
import { singleRef, type MemberRef } from "../identifiers.js";
import { ReeveRawServer, reeveRawDefaults } from "./reeveRaw.js";
import { CanonicalStateFrame, capabilityOf, hasCapability, readNumber, readText, readToggle, StateBuilder } from "./mapperShared.js";

const KEY_POSITION = "cover.position";
const KEY_STATE = "cover.state";
const KEY_TILT_PERCENT = "cover.tiltPercent";
const KEY_TILT_ANGLE = "cover.tiltAngle";

export function coverPositionToMatter(canonicalPercent: number): number {
  const clamped = Math.max(0, Math.min(100, canonicalPercent));
  return Math.round((100 - clamped) * 100);
}

function matterToOpenPercent(percent100ths: number): number {
  return 100 - Math.max(0, Math.min(10000, percent100ths)) / 100;
}

export function matterToCoverPosition(percent100ths: number): number {
  return Math.round(matterToOpenPercent(percent100ths));
}

interface CoverTilt {
  readonly key: string;
  toOpenPercent(value: number): number;
  fromOpenPercent(openPercent: number): number;
}

function coverTilt(descriptor: CapabilityAvailabilityDescriptor): CoverTilt | undefined {
  if (hasCapability(descriptor, KEY_TILT_PERCENT)) {
    return { key: KEY_TILT_PERCENT, toOpenPercent: (value) => value, fromOpenPercent: Math.round };
  }
  const angle = capabilityOf(descriptor, KEY_TILT_ANGLE);
  const min = angle?.min;
  const max = angle?.max;
  if (min === undefined || max === undefined || max <= min) {
    return undefined;
  }
  return {
    key: KEY_TILT_ANGLE,
    toOpenPercent: (value) => ((value - min) / (max - min)) * 100,
    fromOpenPercent: (openPercent) => Math.round(min + (openPercent / 100) * (max - min)),
  };
}

class ReeveTiltingWindowCoveringServer extends WindowCoveringServer.with(
  WindowCovering.Feature.Lift,
  WindowCovering.Feature.Tilt,
  WindowCovering.Feature.PositionAwareLift,
  WindowCovering.Feature.PositionAwareTilt,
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

  override async goToLiftPercentage(request: { liftPercent100thsValue: number }): Promise<void> {
    const canonical = matterToCoverPosition(request.liftPercent100thsValue);
    await this.#publishAndAwait([{ key: KEY_POSITION, kind: "Number", numberValue: canonical }], KEY_POSITION);
    await super.goToLiftPercentage(request);
  }

  override async goToTiltPercentage(request: { tiltPercent100thsValue: number }): Promise<void> {
    const runtime = getEndpointRuntime(this.endpoint.id);
    const tilt = runtime === undefined ? undefined : coverTilt(runtime.descriptor);
    if (tilt !== undefined) {
      const value = tilt.fromOpenPercent(matterToOpenPercent(request.tiltPercent100thsValue));
      await this.#publishAndAwait([{ key: tilt.key, kind: "Number", numberValue: value }], tilt.key);
    }
    await super.goToTiltPercentage(request);
  }

  override async upOrOpen(): Promise<void> {
    await this.#publishAndAwait([{ key: KEY_STATE, kind: "Enum", tokenValue: "open" }], KEY_STATE);
    await this.#keepingTilt(() => super.upOrOpen());
  }

  override async downOrClose(): Promise<void> {
    await this.#publishAndAwait([{ key: KEY_STATE, kind: "Enum", tokenValue: "close" }], KEY_STATE);
    await this.#keepingTilt(() => super.downOrClose());
  }

  async #keepingTilt(move: () => MaybePromise): Promise<void> {
    if (!this.features.tilt) {
      await move();
      return;
    }
    const reported = this.state.currentPositionTiltPercent100ths;
    await move();
    this.state.currentPositionTiltPercent100ths = reported;
    this.state.targetPositionTiltPercent100ths = reported;
    this.state.operationalStatus.tilt = WindowCovering.MovementStatus.Stopped;
  }

  override async stopMotion(): Promise<void> {
    await this.#publishAndAwait([{ key: KEY_STATE, kind: "Enum", tokenValue: "stop" }], KEY_STATE);
    await super.stopMotion();
  }
}

const ReeveLiftWindowCoveringServer = ReeveTiltingWindowCoveringServer.with(
  WindowCovering.Feature.Lift,
  WindowCovering.Feature.PositionAwareLift,
);

function deviceClassToType(token: string | undefined): number | undefined {
  switch (token) {
    case "curtain":
      return WindowCovering.WindowCoveringType.Drapery;
    case "garage":
    case "blind":
    case "shade":
      return WindowCovering.WindowCoveringType.Rollershade;
    default:
      return undefined;
  }
}

function stateToOperationalStatus(token: string | undefined): number | undefined {
  switch (token) {
    case "opening":
      return 1;
    case "closing":
      return 2;
    case "open":
    case "close":
    case "stop":
      return 0;
    default:
      return undefined;
  }
}

function projectTilt(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  const tilt = coverTilt(descriptor);
  if (tilt !== undefined) {
    const value = readNumber(canonicalState, tilt.key);
    if (value !== undefined) {
      b.cluster("windowCovering", "currentPositionTiltPercent100ths", coverPositionToMatter(tilt.toOpenPercent(value)));
    }
    return;
  }
  const angle = readNumber(canonicalState, KEY_TILT_ANGLE);
  if (angle !== undefined && hasCapability(descriptor, KEY_TILT_ANGLE)) {
    b.rawEntry("tiltAngle", String(angle));
  }
}

function projectOperationalStatus(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
  state: string | undefined,
): void {
  if (state !== undefined && hasCapability(descriptor, KEY_STATE)) {
    const op = stateToOperationalStatus(state);
    if (op !== undefined) {
      b.cluster("windowCovering", "operationalStatus", { global: op, lift: op, tilt: 0 });
    }
  }

  const moving = readToggle(canonicalState, "cover.moving");
  if (moving !== undefined && hasCapability(descriptor, "cover.moving") && state === undefined) {
    b.cluster("windowCovering", "operationalStatus", { global: moving ? 1 : 0, lift: moving ? 1 : 0, tilt: 0 });
  }
}

function projectDeviceClass(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  const deviceClass = readText(canonicalState, "cover.deviceClass");
  if (deviceClass !== undefined && hasCapability(descriptor, "cover.deviceClass")) {
    const t = coverTilt(descriptor) === undefined ? deviceClassToType(deviceClass) : undefined;
    if (t !== undefined) {
      b.cluster("windowCovering", "type", t);
    }
    if (deviceClass === "garage") {
      b.rawEntry("deviceClass", "garage");
    }
  }
}

export class CoverMapper implements DeviceMapper {
  readonly deviceType = "Cover" as const;

  matterEndpoints(device: MatterBridgeExposeDevice): readonly EndpointPlan[] {
    const d = device.availabilityDescriptor;
    const hasBattery = hasCapability(d, "cover.batteryLow");

    const tilting = coverTilt(d) !== undefined;

    const composed: unknown[] = [
      tilting ? ReeveTiltingWindowCoveringServer : ReeveLiftWindowCoveringServer,
      BridgedDeviceBasicInformationServer,
      ReeveRawServer,
    ];
    const defaults: Record<string, unknown> = {
      ...reeveRawDefaults([]),
      windowCovering: {
        type: tilting
          ? WindowCovering.WindowCoveringType.TiltBlindLift
          : WindowCovering.WindowCoveringType.Rollershade,
        currentPositionLiftPercent100ths: 0,
        targetPositionLiftPercent100ths: 0,
        operationalStatus: { global: 0, lift: 0, tilt: 0 },
        endProductType: tilting
          ? WindowCovering.EndProductType.InteriorBlind
          : WindowCovering.EndProductType.RollerShade,
        ...(tilting ? { currentPositionTiltPercent100ths: null, targetPositionTiltPercent100ths: null } : {}),
      },
    };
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

    const type = WindowCoveringDevice.with(...(composed as never[]));
    return [{ type, member: singleRef(device.logicalDeviceId), defaults }];
  }

  stateToAttributes(
    _member: MemberRef,
    canonicalState: CanonicalStateFrame,
    descriptor: CapabilityAvailabilityDescriptor,
  ): StateProjection {
    const b = new StateBuilder();

    const position = readNumber(canonicalState, KEY_POSITION);
    if (position !== undefined && hasCapability(descriptor, KEY_POSITION)) {
      b.cluster("windowCovering", "currentPositionLiftPercent100ths", coverPositionToMatter(position));
    }

    projectTilt(b, canonicalState, descriptor);

    const state = readText(canonicalState, KEY_STATE);
    projectOperationalStatus(b, canonicalState, descriptor, state);
    projectDeviceClass(b, canonicalState, descriptor);

    const batteryLow = readToggle(canonicalState, "cover.batteryLow");
    if (batteryLow !== undefined && hasCapability(descriptor, "cover.batteryLow")) {
      b.cluster("powerSource", "batChargeLevel", batteryLow ? PowerSource.BatChargeLevel.Warning : PowerSource.BatChargeLevel.Ok);
    }

    return b.build();
  }
}

export const coverMapper = new CoverMapper();
