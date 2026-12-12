import { Status, StatusResponseError } from "@matter/main/types";
import { DoorLockServer } from "@matter/main/behaviors/door-lock";
import { DoorLock } from "@matter/main/clusters/door-lock";
import { DoorLockDevice } from "@matter/main/devices/door-lock";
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
import { batteryPercentToHalfPercent } from "../valueKinds.js";
import { ReeveRawServer, reeveRawDefaults } from "./reeveRaw.js";
import { CanonicalStateFrame, hasCapability, readNumber, readText, readToggle, StateBuilder } from "./mapperShared.js";

const KEY_LOCK_STATE = "lock.lockState";

export function lockStateToMatter(token: string | undefined): number | undefined {
  switch (token) {
    case "locked":
      return DoorLock.LockState.Locked;
    case "unlocked":
      return DoorLock.LockState.Unlocked;
    case "unlatched":
      return DoorLock.LockState.Unlatched;
    case "jammed":
    case "unknown":
    case "locking":
    case "unlocking":
      return DoorLock.LockState.NotFullyLocked;
    default:
      return undefined;
  }
}

function doorStateToMatter(token: string | undefined): number | undefined {
  switch (token) {
    case "open":
      return DoorLock.DoorState.DoorOpen;
    case "closed":
      return DoorLock.DoorState.DoorClosed;
    case "ajar":
      return DoorLock.DoorState.DoorAjar;
    case "opening":
    case "closing":
      return DoorLock.DoorState.DoorUnspecifiedError;
    default:
      return undefined;
  }
}

async function publishLockState(endpointId: string, token: string): Promise<void> {
  const runtime = getEndpointRuntime(endpointId);
  if (runtime === undefined) {
    return;
  }
  if (!runtime.descriptor.capabilities.some((c) => c.key === KEY_LOCK_STATE && c.controllable)) {
    console.warn("[matter-bridge] bridge.command_rejected_not_controllable", {
      endpoint: endpointId,
      key: KEY_LOCK_STATE,
    });
    throw new StatusResponseError("lock.lockState is not controllable", Status.UnsupportedAccess);
  }
  const values: DeviceCommandValue[] = [{ key: KEY_LOCK_STATE, kind: "Enum", tokenValue: token }];
  const accepted = await runtime.translator.publishAndAwait(values);
  if (!accepted) {
    throw new StatusResponseError("backend rejected lock.lockState", Status.Failure);
  }
}

class ReeveDoorLockServer extends DoorLockServer {
  override async lockDoor(request?: unknown): Promise<void> {
    await publishLockState(this.endpoint.id, "locked");
    await super.lockDoor(request as never);
  }

  override async unlockDoor(request?: unknown): Promise<void> {
    await publishLockState(this.endpoint.id, "unlocked");
    await super.unlockDoor(request as never);
  }
}

class ReeveUnboltingDoorLockServer extends DoorLockServer.with(DoorLock.Feature.Unbolting) {
  override async lockDoor(request?: unknown): Promise<void> {
    await publishLockState(this.endpoint.id, "locked");
    await super.lockDoor(request as never);
  }

  override async unlockDoor(request?: unknown): Promise<void> {
    await publishLockState(this.endpoint.id, "unlatched");
    await super.unlockDoor(request as never);
  }

  override async unboltDoor(request?: unknown): Promise<void> {
    await publishLockState(this.endpoint.id, "unlocked");
    await super.unboltDoor(request as never);
  }
}

const CANONICAL_LOCK_STATE_TOKENS = ["locked", "unlocked", "jammed", "unknown", "locking", "unlocking", "unlatched"] as const;

export function canUnlatch(descriptor: CapabilityAvailabilityDescriptor): boolean {
  const tokens = descriptor.capabilities.find((c) => c.key === KEY_LOCK_STATE)?.allowedTokens ?? [];
  const unnarrowed = CANONICAL_LOCK_STATE_TOKENS.every((token) => tokens.includes(token));
  return tokens.includes("unlatched") && !unnarrowed;
}

function projectLockState(b: StateBuilder, canonicalState: CanonicalStateFrame): void {
  const lockToken = readText(canonicalState, KEY_LOCK_STATE);
  if (lockToken !== undefined) {
    const matterState = lockStateToMatter(lockToken);
    if (matterState !== undefined) {
      b.cluster("doorLock", "lockState", matterState);
    }
    if (lockToken === "jammed") {
      b.rawEntry("lockState", "jammed");
    }
  }
}

function projectBattery(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "lock.batteryLevel")) {
    const pct = readNumber(canonicalState, "lock.batteryLevel");
    if (pct !== undefined) {
      b.cluster("powerSource", "batPercentRemaining", batteryPercentToHalfPercent(pct));
    }
  }
  if (hasCapability(descriptor, "lock.batteryLow")) {
    const low = readToggle(canonicalState, "lock.batteryLow");
    if (low !== undefined) {
      b.cluster("powerSource", "batChargeLevel", low ? PowerSource.BatChargeLevel.Warning : PowerSource.BatChargeLevel.Ok);
    }
  }
}

function projectDoor(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "lock.doorState")) {
    const doorToken = readText(canonicalState, "lock.doorState");
    const matterDoor = doorStateToMatter(doorToken);
    if (matterDoor !== undefined) {
      b.cluster("doorLock", "doorState", matterDoor);
    }
  }

  if (hasCapability(descriptor, "lock.changedBy")) {
    const changedBy = readText(canonicalState, "lock.changedBy");
    if (changedBy !== undefined) {
      b.rawEntry("changedBy", changedBy);
    }
  }
}

export class LockMapper implements DeviceMapper {
  readonly deviceType = "Lock" as const;

  matterEndpoints(device: MatterBridgeExposeDevice): readonly EndpointPlan[] {
    const d = device.availabilityDescriptor;
    const hasBattery = hasCapability(d, "lock.batteryLevel") || hasCapability(d, "lock.batteryLow");
    const hasDoorState = hasCapability(d, "lock.doorState");

    const unlatch = canUnlatch(d);
    const lockServer = unlatch
      ? hasDoorState
        ? ReeveUnboltingDoorLockServer.with(DoorLock.Feature.Unbolting, DoorLock.Feature.DoorPositionSensor)
        : ReeveUnboltingDoorLockServer
      : hasDoorState
        ? ReeveDoorLockServer.with(DoorLock.Feature.DoorPositionSensor)
        : ReeveDoorLockServer;
    const composed: unknown[] = [lockServer, BridgedDeviceBasicInformationServer, ReeveRawServer];
    const defaults: Record<string, unknown> = {
      ...reeveRawDefaults([]),
      doorLock: {
        lockState: DoorLock.LockState.Locked,
        lockType: 0,
        actuatorEnabled: true,
        operatingMode: DoorLock.OperatingMode.Normal,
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
        batPercentRemaining: 200,
      };
    }

    const type = DoorLockDevice.with(...(composed as never[]));
    return [{ type, member: singleRef(device.logicalDeviceId), defaults }];
  }

  stateToAttributes(
    _member: MemberRef,
    canonicalState: CanonicalStateFrame,
    descriptor: CapabilityAvailabilityDescriptor,
  ): StateProjection {
    const b = new StateBuilder();

    projectLockState(b, canonicalState);
    projectBattery(b, canonicalState, descriptor);
    projectDoor(b, canonicalState, descriptor);

    return b.build();
  }
}

export const lockMapper = new LockMapper();
