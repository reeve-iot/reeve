import { Endpoint } from "@matter/main";
import { Status, StatusResponseError } from "@matter/main/types";
import { OnOffServer } from "@matter/main/behaviors/on-off";
import { OnOff } from "@matter/main/clusters/on-off";
import { OnOffPlugInUnitDevice } from "@matter/main/devices/on-off-plug-in-unit";
import { LevelControlServer } from "@matter/main/behaviors/level-control";
import { LevelControl } from "@matter/main/clusters/level-control";
import { BridgedDeviceBasicInformationServer } from "@matter/main/behaviors/bridged-device-basic-information";

import type { CapabilityAvailabilityDescriptor, MatterBridgeExposeDevice } from "../../protocol/index.js";
import type {
  CommandWiringContext,
  DeviceMapper,
  EndpointPlan,
  StateProjection,
} from "../DeviceMapper.js";
import { getEndpointRuntime } from "../EndpointRuntime.js";
import { ReeveRawServer, reeveRawDefaults } from "./reeveRaw.js";
import { singleRef, type MemberRef } from "../identifiers.js";
import { brightnessToLevel, levelToBrightness } from "../valueKinds.js";
import { CanonicalStateFrame, hasCapability, isControllable, readNumber, readText, readToggle, StateBuilder } from "./mapperShared.js";
import { allowedTokensFor, makeModeSelectServer, modeSelectDefaults, tokenToModeIndex } from "./modeSelect.js";

const KEY_IS_ON = "siren.isOn";
const KEY_VOLUME = "siren.volume";
const KEY_TONE = "siren.tone";

class ReeveSirenOnOffServer extends OnOffServer.with(OnOff.Feature.Lighting) {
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
      throw new StatusResponseError("siren.isOn is not controllable", Status.UnsupportedAccess);
    }
    const accepted = await runtime.translator.publishAndAwait([{ key: KEY_IS_ON, kind: "Toggle", boolValue: value }]);
    if (!accepted) {
      throw new StatusResponseError("backend rejected siren.isOn", Status.Failure);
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

const SirenToneModeServer = makeModeSelectServer(KEY_TONE, "OpenEnum");

function projectVolumeAndTone(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, KEY_VOLUME)) {
    const vol = readNumber(canonicalState, KEY_VOLUME);
    if (vol !== undefined) {
      b.cluster("levelControl", "currentLevel", brightnessToLevel(vol));
    }
  }

  if (hasCapability(descriptor, KEY_TONE)) {
    const tone = readText(canonicalState, KEY_TONE);
    if (tone !== undefined) {
      const idx = tokenToModeIndex(allowedTokensFor(descriptor, KEY_TONE), tone);
      if (idx !== undefined) {
        b.cluster("modeSelect", "currentMode", idx);
      }
      b.rawEntry("tone", tone);
    }
  }
}

function projectDurationAndStrobe(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "siren.duration")) {
    const duration = readNumber(canonicalState, "siren.duration");
    if (duration !== undefined) {
      b.rawEntry("duration", String(duration));
    }
  }
  if (hasCapability(descriptor, "siren.strobe")) {
    const strobe = readToggle(canonicalState, "siren.strobe");
    if (strobe !== undefined) {
      b.rawEntry("strobe", strobe ? "on" : "off");
    }
  }
}

export class SirenMapper implements DeviceMapper {
  readonly deviceType = "Siren" as const;

  matterEndpoints(device: MatterBridgeExposeDevice): readonly EndpointPlan[] {
    const d = device.availabilityDescriptor;
    const hasVolume = hasCapability(d, KEY_VOLUME);
    const hasTone = hasCapability(d, KEY_TONE);

    const composed: unknown[] = [ReeveSirenOnOffServer, BridgedDeviceBasicInformationServer, ReeveRawServer];
    const defaults: Record<string, unknown> = { ...reeveRawDefaults([]), onOff: { onOff: false } };

    if (hasVolume) {
      composed.push(LevelControlServer.with(LevelControl.Feature.OnOff, LevelControl.Feature.Lighting));
      defaults["levelControl"] = {
        currentLevel: 1,
        minLevel: 1,
        maxLevel: 254,
        onLevel: 254,
        options: {},
      };
    }
    if (hasTone) {
      composed.push(SirenToneModeServer);
      defaults["modeSelect"] = modeSelectDefaults("Tone", allowedTokensFor(d, KEY_TONE));
    }

    const type = OnOffPlugInUnitDevice.with(...(composed as never[]));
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
    }

    projectVolumeAndTone(b, canonicalState, descriptor);
    projectDurationAndStrobe(b, canonicalState, descriptor);

    return b.build();
  }

  wireCommands(ctx: CommandWiringContext): void {
    const endpoint = ctx.endpoint as Endpoint;
    const events = endpoint.events as Record<string, Record<string, { on(cb: (v: unknown) => void): void } | undefined>>;

    if (hasCapability(ctx.descriptor, KEY_VOLUME)) {
      events["levelControl"]?.["currentLevel$Changed"]?.on((value) => {
        const level = value as number | null;
        if (level === null) {
          return;
        }
        if (ctx.isEcho("levelControl", "currentLevel", level)) {
          return;
        }
        if (!isControllable(ctx.descriptor, KEY_VOLUME)) {
          console.warn("[matter-bridge] bridge.command_rejected_not_controllable", {
            endpoint: endpoint.id,
            key: KEY_VOLUME,
          });
          return;
        }
        ctx.publishOptimistic([{ key: KEY_VOLUME, kind: "Number", numberValue: levelToBrightness(level) }]);
      });
    }
  }
}

export const sirenMapper = new SirenMapper();
