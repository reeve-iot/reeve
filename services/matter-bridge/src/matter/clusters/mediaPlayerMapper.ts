import { Endpoint } from "@matter/main";
import { Status, StatusResponseError } from "@matter/main/types";
import { MediaPlaybackServer } from "@matter/main/behaviors/media-playback";
import { MediaPlayback } from "@matter/main/clusters/media-playback";
import { MediaInputServer } from "@matter/main/behaviors/media-input";
import { KeypadInputServer } from "@matter/main/behaviors/keypad-input";
import { KeypadInput } from "@matter/main/clusters/keypad-input";
import { LevelControlServer } from "@matter/main/behaviors/level-control";
import { LevelControl } from "@matter/main/clusters/level-control";
import { OnOffServer } from "@matter/main/behaviors/on-off";
import { OnOff } from "@matter/main/clusters/on-off";
import { CastingVideoPlayerDevice } from "@matter/main/devices/casting-video-player";
import { OnOffPlugInUnitDevice } from "@matter/main/devices/on-off-plug-in-unit";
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
import { brightnessToLevel, levelToBrightness } from "../valueKinds.js";
import { CanonicalStateFrame, hasCapability, isControllable, readNumber, readText, readToggle, StateBuilder } from "./mapperShared.js";
import { allowedTokensFor, makeModeSelectServer, modeSelectDefaults, tokenToModeIndex } from "./modeSelect.js";

const KEY_VOLUME = "mediaplayer.volume";
const KEY_IS_MUTED = "mediaplayer.isMuted";
const KEY_COMMAND = "mediaplayer.command";
const KEY_POSITION = "mediaplayer.position";
const KEY_SOURCE = "mediaplayer.source";
const KEY_SOUND_MODE = "mediaplayer.soundMode";

function stateToPlayback(token: string | undefined): MediaPlayback.PlaybackState | undefined {
  switch (token) {
    case "playing":
      return MediaPlayback.PlaybackState.Playing;
    case "paused":
      return MediaPlayback.PlaybackState.Paused;
    case "buffering":
      return MediaPlayback.PlaybackState.Buffering;
    case "off":
    case "idle":
    case "standby":
    case "on":
      return MediaPlayback.PlaybackState.NotPlaying;
    default:
      return undefined;
  }
}

function publishTransport(endpoint: Endpoint, token: string): boolean {
  const runtime = getEndpointRuntime(endpoint.id);
  if (runtime === undefined) {
    return false;
  }
  if (!runtime.descriptor.capabilities.some((c) => c.key === KEY_COMMAND && c.controllable)) {
    console.warn("[matter-bridge] bridge.command_rejected_not_controllable", { endpoint: endpoint.id, key: KEY_COMMAND });
    return false;
  }
  runtime.translator.publishOptimistic([{ key: KEY_COMMAND, kind: "Enum", tokenValue: token }]);
  return true;
}

const PLAYBACK_OK = { status: MediaPlayback.Status.Success };

class ReeveMediaPlaybackServer extends MediaPlaybackServer.with(MediaPlayback.Feature.AdvancedSeek) {
  override play(): MediaPlayback.PlaybackResponse {
    publishTransport(this.endpoint, "play");
    return PLAYBACK_OK;
  }

  override pause(): MediaPlayback.PlaybackResponse {
    publishTransport(this.endpoint, "pause");
    return PLAYBACK_OK;
  }

  override stop(): MediaPlayback.PlaybackResponse {
    publishTransport(this.endpoint, "stop");
    return PLAYBACK_OK;
  }

  override next(): MediaPlayback.PlaybackResponse {
    publishTransport(this.endpoint, "next");
    return PLAYBACK_OK;
  }

  override previous(): MediaPlayback.PlaybackResponse {
    publishTransport(this.endpoint, "previous");
    return PLAYBACK_OK;
  }

  override seek(request: { position: number | bigint }): MediaPlayback.PlaybackResponse {
    const runtime = getEndpointRuntime(this.endpoint.id);
    if (runtime?.descriptor.capabilities.some((c) => c.key === KEY_POSITION && c.controllable)) {
      const seconds = Math.round(Number(request.position) / 1000);
      runtime.translator.publishOptimistic([{ key: KEY_POSITION, kind: "Number", numberValue: seconds }]);
    } else if (runtime !== undefined) {
      console.warn("[matter-bridge] bridge.command_rejected_not_controllable", { endpoint: this.endpoint.id, key: KEY_POSITION });
    }
    return PLAYBACK_OK;
  }
}

class ReeveSpeakerMuteServer extends OnOffServer {
  async #publishMute(muted: boolean): Promise<void> {
    const runtime = getEndpointRuntime(this.endpoint.id);
    if (runtime === undefined) {
      return;
    }
    if (!runtime.descriptor.capabilities.some((c) => c.key === KEY_IS_MUTED && c.controllable)) {
      console.warn("[matter-bridge] bridge.command_rejected_not_controllable", { endpoint: this.endpoint.id, key: KEY_IS_MUTED });
      throw new StatusResponseError("mediaplayer.isMuted is not controllable", Status.UnsupportedAccess);
    }
    const accepted = await runtime.translator.publishAndAwait([{ key: KEY_IS_MUTED, kind: "Toggle", boolValue: muted }]);
    if (!accepted) {
      throw new StatusResponseError("backend rejected mediaplayer.isMuted", Status.Failure);
    }
  }

  override async on(): Promise<void> {
    await this.#publishMute(false);
    await super.on();
  }

  override async off(): Promise<void> {
    await this.#publishMute(true);
    await super.off();
  }
}

class ReeveFallbackOnOffServer extends OnOffServer.with(OnOff.Feature.Lighting) {
  async #publish(value: boolean): Promise<void> {
    const runtime = getEndpointRuntime(this.endpoint.id);
    if (runtime === undefined) {
      return;
    }
    if (!runtime.descriptor.capabilities.some((c) => c.key === KEY_IS_MUTED && c.controllable)) {
      console.warn("[matter-bridge] bridge.command_rejected_not_controllable", { endpoint: this.endpoint.id, key: KEY_IS_MUTED });
      throw new StatusResponseError("mediaplayer.isMuted is not controllable", Status.UnsupportedAccess);
    }
    const accepted = await runtime.translator.publishAndAwait([{ key: KEY_IS_MUTED, kind: "Toggle", boolValue: !value }]);
    if (!accepted) {
      throw new StatusResponseError("backend rejected mediaplayer.isMuted", Status.Failure);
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

const KEY_TO_COMMAND: ReadonlyMap<KeypadInput.CecKeyCode, string> = new Map([
  [KeypadInput.CecKeyCode.Play, "play"],
  [KeypadInput.CecKeyCode.PlayFunction, "play"],
  [KeypadInput.CecKeyCode.Pause, "pause"],
  [KeypadInput.CecKeyCode.Stop, "stop"],
  [KeypadInput.CecKeyCode.StopFunction, "stop"],
  [KeypadInput.CecKeyCode.Forward, "next"],
  [KeypadInput.CecKeyCode.Backward, "previous"],
]);

class ReeveKeypadInputServer extends KeypadInputServer {
  override sendKey(request: KeypadInput.SendKeyRequest): KeypadInput.SendKeyResponse {
    const token = KEY_TO_COMMAND.get(request.keyCode);
    const allowed = getEndpointRuntime(this.endpoint.id)?.descriptor.capabilities.find((c) => c.key === KEY_COMMAND)?.allowedTokens;
    if (token === undefined || allowed?.includes(token) === false || !publishTransport(this.endpoint, token)) {
      return { status: KeypadInput.Status.UnsupportedKey };
    }
    return { status: KeypadInput.Status.Success };
  }
}

class ReeveMediaInputServer extends MediaInputServer {
  override selectInput(request: { index: number }): void {
    const runtime = getEndpointRuntime(this.endpoint.id);
    const token = runtime?.descriptor.capabilities.find((c) => c.key === KEY_SOURCE)?.allowedTokens?.[request.index];
    if (runtime === undefined || token === undefined) {
      throw new StatusResponseError(`no input at index ${request.index}`, Status.ConstraintError);
    }
    if (!runtime.descriptor.capabilities.some((c) => c.key === KEY_SOURCE && c.controllable)) {
      console.warn("[matter-bridge] bridge.command_rejected_not_controllable", { endpoint: this.endpoint.id, key: KEY_SOURCE });
      throw new StatusResponseError("mediaplayer.source is not controllable", Status.UnsupportedAccess);
    }
    runtime.translator.publishOptimistic([{ key: KEY_SOURCE, kind: "OpenEnum", textValue: token }]);
    this.state.currentInput = request.index;
  }

  override showInputStatus(): void {
    throw new StatusResponseError("Reeve has no input status overlay", Status.UnsupportedCommand);
  }

  override hideInputStatus(): void {
    throw new StatusResponseError("Reeve has no input status overlay", Status.UnsupportedCommand);
  }
}

const SoundModeServer = makeModeSelectServer(KEY_SOUND_MODE, "OpenEnum");

function inputList(tokens: readonly string[]): Array<{ index: number; inputType: number; name: string; description: string }> {
  return tokens.map((token, index) => ({ index, inputType: 0, name: token, description: token }));
}

function projectVolumeAndMute(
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

  if (hasCapability(descriptor, KEY_IS_MUTED)) {
    const muted = readToggle(canonicalState, KEY_IS_MUTED);
    if (muted !== undefined) {
      b.cluster("onOff", "onOff", !muted);
    }
  }
}

function projectPlayback(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "mediaplayer.state")) {
    const state = stateToPlayback(readText(canonicalState, "mediaplayer.state"));
    if (state !== undefined) {
      b.cluster("mediaPlayback", "currentState", state);
    }
  }

  if (hasCapability(descriptor, KEY_POSITION)) {
    const pos = readNumber(canonicalState, KEY_POSITION);
    if (pos !== undefined) {
      b.cluster("mediaPlayback", "sampledPosition", { updatedAt: 0, position: Math.round(pos * 1000) });
    }
  }
  if (hasCapability(descriptor, "mediaplayer.duration")) {
    const dur = readNumber(canonicalState, "mediaplayer.duration");
    if (dur !== undefined && dur > 0) {
      b.cluster("mediaPlayback", "duration", Math.round(dur * 1000));
    }
  }
}

function projectSourceAndSoundMode(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, KEY_SOURCE)) {
    const source = readText(canonicalState, KEY_SOURCE);
    if (source !== undefined) {
      const tokens = descriptor.capabilities.find((c) => c.key === KEY_SOURCE)?.allowedTokens ?? [];
      const idx = tokens.indexOf(source);
      if (idx >= 0) {
        b.cluster("mediaInput", "currentInput", idx);
      }
      b.rawEntry("source", source);
    }
  }

  if (hasCapability(descriptor, KEY_SOUND_MODE)) {
    const soundMode = readText(canonicalState, KEY_SOUND_MODE);
    if (soundMode !== undefined) {
      const idx = tokenToModeIndex(allowedTokensFor(descriptor, KEY_SOUND_MODE), soundMode);
      if (idx !== undefined) {
        b.cluster("modeSelect", "currentMode", idx);
      }
      b.rawEntry("soundMode", soundMode);
    }
  }
}

function projectPower(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "mediaplayer.isOn")) {
    const on = readToggle(canonicalState, "mediaplayer.isOn");
    if (on !== undefined) {
      b.rawEntry("isOn", on ? "on" : "off");
    }
  }
}

function projectMediaInfo(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, "mediaplayer.mediaTitle")) {
    const title = readText(canonicalState, "mediaplayer.mediaTitle");
    if (title !== undefined) {
      b.rawEntry("mediaTitle", title);
    }
  }
  if (hasCapability(descriptor, "mediaplayer.mediaArtist")) {
    const artist = readText(canonicalState, "mediaplayer.mediaArtist");
    if (artist !== undefined) {
      b.rawEntry("mediaArtist", artist);
    }
  }
}

export class MediaPlayerMapper implements DeviceMapper {
  readonly deviceType = "MediaPlayer" as const;

  matterEndpoints(device: MatterBridgeExposeDevice, ctx: MapperContext = DEFAULT_MAPPER_CONTEXT): readonly EndpointPlan[] {
    const d = device.availabilityDescriptor;
    const hasVolume = hasCapability(d, KEY_VOLUME);
    const hasSource = hasCapability(d, KEY_SOURCE);
    const hasSoundMode = hasCapability(d, KEY_SOUND_MODE);
    const sourceTokens = d.capabilities.find((c) => c.key === KEY_SOURCE)?.allowedTokens ?? [];

    const composed: unknown[] = [
      ReeveSpeakerMuteServer,
      ReeveMediaPlaybackServer,
      ReeveKeypadInputServer,
      BridgedDeviceBasicInformationServer,
      ReeveRawServer,
    ];
    const defaults: Record<string, unknown> = {
      ...reeveRawDefaults([]),
      onOff: { onOff: true },
      mediaPlayback: {
        currentState: MediaPlayback.PlaybackState.NotPlaying,
        sampledPosition: null,
        duration: null,
      },
    };

    if (hasVolume) {
      composed.push(LevelControlServer.with(LevelControl.Feature.OnOff));
      defaults["levelControl"] = { currentLevel: 1, minLevel: 1, maxLevel: 254, onLevel: 254, options: {} };
    }
    if (hasSource) {
      composed.push(ReeveMediaInputServer);
      defaults["mediaInput"] = { inputList: inputList(sourceTokens), currentInput: 0 };
    }
    if (hasSoundMode) {
      composed.push(SoundModeServer);
      defaults["modeSelect"] = modeSelectDefaults("SoundMode", allowedTokensFor(d, KEY_SOUND_MODE));
    }

    const primaryType = CastingVideoPlayerDevice.with(...(composed as never[]));
    const plans: EndpointPlan[] = [{ type: primaryType, member: singleRef(device.logicalDeviceId), defaults }];

    if (ctx.config.composeLcdFallback) {
      const fallbackComposed: unknown[] = [ReeveFallbackOnOffServer, BridgedDeviceBasicInformationServer];
      const fallbackDefaults: Record<string, unknown> = { onOff: { onOff: true } };
      if (hasVolume) {
        fallbackComposed.push(LevelControlServer.with(LevelControl.Feature.OnOff, LevelControl.Feature.Lighting));
        fallbackDefaults["levelControl"] = { currentLevel: 1, minLevel: 1, maxLevel: 254, onLevel: 254, options: {} };
      }
      plans.push({
        type: OnOffPlugInUnitDevice.with(...(fallbackComposed as never[])),
        member: channelRef(device.logicalDeviceId, 0),
        label: `${device.friendlyName} (speaker)`,
        defaults: fallbackDefaults,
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

    projectVolumeAndMute(b, canonicalState, descriptor);

    if (isFallback) {
      return b.build();
    }

    projectPlayback(b, canonicalState, descriptor);
    projectSourceAndSoundMode(b, canonicalState, descriptor);
    projectMediaInfo(b, canonicalState, descriptor);
    projectPower(b, canonicalState, descriptor);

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
          console.warn("[matter-bridge] bridge.command_rejected_not_controllable", { endpoint: endpoint.id, key: KEY_VOLUME });
          return;
        }
        const values: DeviceCommandValue[] = [{ key: KEY_VOLUME, kind: "Number", numberValue: levelToBrightness(level) }];
        ctx.publishOptimistic(values);
      });
    }
  }
}

export const mediaPlayerMapper = new MediaPlayerMapper();
