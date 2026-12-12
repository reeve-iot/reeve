import { Endpoint } from "@matter/main";
import { Status, StatusResponseError } from "@matter/main/types";
import { ChimeDevice } from "@matter/main/devices/chime";
import { ChimeServer } from "@matter/main/behaviors/chime";
import { BridgedDeviceBasicInformationServer } from "@matter/main/behaviors/bridged-device-basic-information";

import type {
  CapabilityAvailabilityDescriptor,
  DeviceCommandValue,
  MatterBridgeExposeDevice,
} from "../../protocol/index.js";
import type { CommandWiringContext, DeviceMapper, EndpointPlan, StateProjection } from "../DeviceMapper.js";
import { getEndpointRuntime } from "../EndpointRuntime.js";
import { ReeveRawServer, reeveRawDefaults } from "./reeveRaw.js";
import { singleRef, type MemberRef } from "../identifiers.js";
import {
  CanonicalStateFrame,
  hasCapability,
  isControllable,
  readText,
  readToggle,
  StateBuilder,
} from "./mapperShared.js";
import { allowedTokensFor, tokenToModeIndex } from "./modeSelect.js";

const KEY_COMMAND = "chime.command";
const KEY_SOUND = "chime.sound";
const KEY_ENABLED = "chime.enabled";
const PLAY_TOKEN = "play";
const FALLBACK_SOUND = "Default";
const MAX_INSTALLED_SOUNDS = 255;

function installedSounds(descriptor: CapabilityAvailabilityDescriptor): Array<{ chimeId: number; name: string }> {
  const tokens = allowedTokensFor(descriptor, KEY_SOUND).slice(0, MAX_INSTALLED_SOUNDS);
  const names = tokens.length > 0 ? tokens : [FALLBACK_SOUND];
  return names.map((name, chimeId) => ({ chimeId, name }));
}

class ReeveChimeServer extends ChimeServer {
  override async playChimeSound(request: { chimeId?: number | null }): Promise<void> {
    const runtime = getEndpointRuntime(this.endpoint.id);
    if (runtime === undefined) {
      return;
    }
    if (!isControllable(runtime.descriptor, KEY_COMMAND)) {
      console.warn("[matter-bridge] bridge.command_rejected_not_controllable", {
        endpoint: this.endpoint.id,
        key: KEY_COMMAND,
      });
      throw new StatusResponseError("chime.command is not controllable", Status.UnsupportedAccess);
    }
    const values: DeviceCommandValue[] = [];
    if (typeof request.chimeId === "number" && isControllable(runtime.descriptor, KEY_SOUND)) {
      const sound = allowedTokensFor(runtime.descriptor, KEY_SOUND)[request.chimeId];
      if (sound === undefined) {
        throw new StatusResponseError("unknown chime sound", Status.NotFound);
      }
      values.push({ key: KEY_SOUND, kind: "OpenEnum", textValue: sound });
    }
    values.push({ key: KEY_COMMAND, kind: "Enum", tokenValue: PLAY_TOKEN });
    const accepted = await runtime.translator.publishAndAwait(values);
    if (!accepted) {
      throw new StatusResponseError("backend rejected chime.command", Status.Failure);
    }
  }
}

export class ChimeMapper implements DeviceMapper {
  readonly deviceType = "Chime" as const;

  matterEndpoints(device: MatterBridgeExposeDevice): readonly EndpointPlan[] {
    const type = ChimeDevice.with(ReeveChimeServer, BridgedDeviceBasicInformationServer, ReeveRawServer);
    const defaults: Record<string, unknown> = {
      ...reeveRawDefaults([]),
      chime: { installedChimeSounds: installedSounds(device.availabilityDescriptor), selectedChime: 0, enabled: true },
    };
    return [{ type, member: singleRef(device.logicalDeviceId), defaults }];
  }

  stateToAttributes(
    _member: MemberRef,
    canonicalState: CanonicalStateFrame,
    descriptor: CapabilityAvailabilityDescriptor,
  ): StateProjection {
    const b = new StateBuilder();

    if (hasCapability(descriptor, KEY_SOUND)) {
      const sound = readText(canonicalState, KEY_SOUND);
      if (sound !== undefined) {
        const index = tokenToModeIndex(allowedTokensFor(descriptor, KEY_SOUND), sound);
        if (index !== undefined) {
          b.cluster("chime", "selectedChime", index);
        }
        b.rawEntry("sound", sound);
      }
    }

    if (hasCapability(descriptor, KEY_ENABLED)) {
      const enabled = readToggle(canonicalState, KEY_ENABLED);
      if (enabled !== undefined) {
        b.cluster("chime", "enabled", enabled);
      }
    }

    return b.build();
  }

  wireCommands(ctx: CommandWiringContext): void {
    const endpoint = ctx.endpoint as Endpoint;
    const events = endpoint.events as Record<string, Record<string, { on(cb: (v: unknown) => void): void } | undefined>>;

    events["chime"]?.["selectedChime$Changed"]?.on((value) => {
      const index = value as number;
      if (ctx.isEcho("chime", "selectedChime", index)) {
        return;
      }
      const sound = allowedTokensFor(ctx.descriptor, KEY_SOUND)[index];
      if (sound === undefined) {
        return;
      }
      if (!isControllable(ctx.descriptor, KEY_SOUND)) {
        console.warn("[matter-bridge] bridge.command_rejected_not_controllable", {
          endpoint: endpoint.id,
          key: KEY_SOUND,
        });
        return;
      }
      ctx.publishOptimistic([{ key: KEY_SOUND, kind: "OpenEnum", textValue: sound }]);
    });

    events["chime"]?.["enabled$Changed"]?.on((value) => {
      const enabled = value as boolean;
      if (ctx.isEcho("chime", "enabled", enabled)) {
        return;
      }
      if (!isControllable(ctx.descriptor, KEY_ENABLED)) {
        console.warn("[matter-bridge] bridge.command_rejected_not_controllable", {
          endpoint: endpoint.id,
          key: KEY_ENABLED,
        });
        return;
      }
      ctx.publishOptimistic([{ key: KEY_ENABLED, kind: "Toggle", boolValue: enabled }]);
    });
  }
}

export const chimeMapper = new ChimeMapper();
