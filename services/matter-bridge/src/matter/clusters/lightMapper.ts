import { Endpoint } from "@matter/main";
import { Status, StatusResponseError } from "@matter/main/types";
import { OnOffServer } from "@matter/main/behaviors/on-off";
import { OnOff } from "@matter/main/clusters/on-off";
import { LevelControlServer } from "@matter/main/behaviors/level-control";
import { LevelControl } from "@matter/main/clusters/level-control";
import { ColorControlServer, miredsToXy } from "@matter/main/behaviors/color-control";
import { ColorControl } from "@matter/main/clusters/color-control";
import { BridgedDeviceBasicInformationServer } from "@matter/main/behaviors/bridged-device-basic-information";
import { OnOffLightDevice } from "@matter/main/devices/on-off-light";
import { DimmableLightDevice } from "@matter/main/devices/dimmable-light";
import { ColorTemperatureLightDevice } from "@matter/main/devices/color-temperature-light";
import { ExtendedColorLightDevice } from "@matter/main/devices/extended-color-light";

import type {
  CapabilityAvailabilityDescriptor,
  ColorValue,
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
  brightnessToLevel,
  hueDegreesToMatter,
  kelvinToMireds,
  levelToBrightness,
  matterHueToDegrees,
  matterSaturationToPercent,
  matterToXy,
  miredsToKelvin,
  rgbToHsv,
  rgbToXy,
  saturationPercentToMatter,
  hsvToRgb,
  xyToMatter,
  xyToRgb,
} from "../valueKinds.js";
import {
  CanonicalStateFrame,
  hasCapability,
  isControllable,
  readColor,
  readNumber,
  readText,
  readToggle,
  StateBuilder,
} from "./mapperShared.js";
import { ReeveRawServer, reeveRawDefaults } from "./reeveRaw.js";

const KEY_IS_ON = "light.isOn";
const KEY_BRIGHTNESS = "light.brightness";
const KEY_COLOR_TEMP = "light.colorTemperature";
const KEY_COLOR = "light.color";
const KEY_EFFECT = "light.effect";
const KEY_COLOR_MODE = "light.colorMode";
const KEY_TRANSITION = "light.transition";
const KEY_EFFECT_SPEED = "light.effectSpeed";
const KEY_MUSIC_MODE = "light.musicMode";
const KEY_MUSIC_EFFECT = "light.musicEffect";

const LightLevelControlServer = LevelControlServer.with(LevelControl.Feature.OnOff, LevelControl.Feature.Lighting);

const DEFAULT_CT_MIN_MIREDS = 1;
const DEFAULT_CT_MAX_MIREDS = 1000;

const RGB_ONLY_CT_BOUNDS = { min: 153, max: 500 };

class ReeveColorControlServer extends ColorControlServer.with(
  ColorControl.Feature.HueSaturation,
  ColorControl.Feature.Xy,
  ColorControl.Feature.ColorTemperature,
) {
  override async switchColorMode(oldMode: ColorControl.ColorMode, newMode: ColorControl.ColorMode) {
    if (
      oldMode !== ColorControl.ColorMode.CurrentXAndCurrentY ||
      newMode !== ColorControl.ColorMode.CurrentHueAndCurrentSaturation
    ) {
      return super.switchColorMode(oldMode, newMode);
    }
    await this.stopAllColorMovement();
    const rgb = xyToRgb(matterToXy(this.state.currentX), matterToXy(this.state.currentY));
    const hsv = rgbToHsv(rgb.red, rgb.green, rgb.blue);
    this.state.currentHue = hueDegreesToMatter(hsv.hueDegrees);
    this.state.currentSaturation = saturationPercentToMatter(hsv.saturationPercent);
  }
}

export class ReeveOnOffServer extends OnOffServer.with(OnOff.Feature.Lighting) {
  async #publishIsOn(value: boolean): Promise<void> {
    const runtime = getEndpointRuntime(this.endpoint.id);
    if (runtime === undefined) {
      return;
    }
    if (!isControllable(runtime.descriptor, KEY_IS_ON)) {
      console.warn("[matter-bridge] bridge.command_rejected_not_controllable", {
        endpoint: this.endpoint.id,
        key: KEY_IS_ON,
      });
      throw new StatusResponseError("light.isOn is not controllable", Status.UnsupportedAccess);
    }
    const values: DeviceCommandValue[] = [{ key: KEY_IS_ON, kind: "Toggle", boolValue: value }];
    const accepted = await runtime.translator.publishAndAwait(values);
    if (!accepted) {
      throw new StatusResponseError("backend rejected light.isOn", Status.Failure);
    }
  }

  override async on(): Promise<void> {
    await this.#publishIsOn(true);
    await super.on();
  }

  override async off(): Promise<void> {
    await this.#publishIsOn(false);
    await super.off();
  }
}

function colorTempMiredsBounds(descriptor: CapabilityAvailabilityDescriptor): { min: number; max: number } {
  const cap = descriptor.capabilities.find((c) => c.key === KEY_COLOR_TEMP);
  if (cap?.min !== undefined && cap?.max !== undefined && cap.min > 0 && cap.max > 0) {
    const minMireds = kelvinToMireds(cap.max, 1, 0xfeff);
    const maxMireds = kelvinToMireds(cap.min, 1, 0xfeff);
    return { min: Math.min(minMireds, maxMireds), max: Math.max(minMireds, maxMireds) };
  }
  return { min: DEFAULT_CT_MIN_MIREDS, max: DEFAULT_CT_MAX_MIREDS };
}

function projectBrightness(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
  isOnState: boolean | undefined,
): boolean | undefined {
  let onOff = isOnState;

  if (hasCapability(descriptor, KEY_BRIGHTNESS)) {
    const pct = readNumber(canonicalState, KEY_BRIGHTNESS);
    if (pct !== undefined) {
      if (pct <= 0) {
        onOff = false;
      } else {
        b.cluster("levelControl", "currentLevel", brightnessToLevel(pct));
      }
    }
  }
  return onOff;
}

function projectColorTemperature(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): { x: number; y: number } | undefined {
  let ctXy: { x: number; y: number } | undefined;
  if (hasCapability(descriptor, KEY_COLOR_TEMP)) {
    const kelvin = readNumber(canonicalState, KEY_COLOR_TEMP);
    if (kelvin !== undefined) {
      const bounds = colorTempMiredsBounds(descriptor);
      const mireds = kelvinToMireds(kelvin, bounds.min, bounds.max);
      b.cluster("colorControl", "colorTemperatureMireds", mireds);
      const xy = miredsToXy(mireds);
      ctXy = xy === undefined ? undefined : { x: xy[0], y: xy[1] };
    }
  }
  return ctXy;
}

function projectColor(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
  ctXy: { x: number; y: number } | undefined,
): void {
  if (hasCapability(descriptor, KEY_COLOR)) {
    const color = readColor(canonicalState, KEY_COLOR);
    const ctActive = colorModeToMatter(readText(canonicalState, KEY_COLOR_MODE)) === 2;
    const xy = ctXy !== undefined && (ctActive || !color) ? ctXy : color ? colorToXy(color) : undefined;
    if (xy !== undefined) {
      b.cluster("colorControl", "currentX", xyToMatter(xy.x));
      b.cluster("colorControl", "currentY", xyToMatter(xy.y));
    }
    if (color) {
      projectColorChannels(b, color);
    }
  }
}

function projectColorChannels(b: StateBuilder, color: NonNullable<ReturnType<typeof readColor>>): void {
  const hsv = colorToHsv(color);
  b.cluster("colorControl", "currentHue", hueDegreesToMatter(hsv.hueDegrees));
  b.cluster("colorControl", "currentSaturation", saturationPercentToMatter(hsv.saturationPercent));
  if (color.white !== undefined) {
    b.rawEntry("white", String(color.white));
  }
  if (color.warmWhite !== undefined) {
    b.rawEntry("warmWhite", String(color.warmWhite));
  }
  if (color.coldWhite !== undefined) {
    b.rawEntry("coldWhite", String(color.coldWhite));
  }
}

function projectColorMode(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, KEY_COLOR_MODE)) {
    const mode = readText(canonicalState, KEY_COLOR_MODE);
    if (mode !== undefined) {
      const matterMode = colorModeToMatter(mode);
      if (matterMode !== undefined) {
        b.cluster("colorControl", "colorMode", matterMode);
        b.cluster("colorControl", "enhancedColorMode", matterMode);
      } else {
        b.rawEntry("colorMode", mode);
      }
    }
  }
}

function projectRawEntries(
  b: StateBuilder,
  canonicalState: CanonicalStateFrame,
  descriptor: CapabilityAvailabilityDescriptor,
): void {
  if (hasCapability(descriptor, KEY_EFFECT)) {
    const effect = readText(canonicalState, KEY_EFFECT);
    if (effect !== undefined) {
      b.rawEntry("effect", effect);
    }
  }

  if (hasCapability(descriptor, KEY_TRANSITION)) {
    const seconds = readNumber(canonicalState, KEY_TRANSITION);
    if (seconds !== undefined) {
      b.rawEntry("transition", String(seconds));
    }
  }

  if (hasCapability(descriptor, KEY_EFFECT_SPEED)) {
    const percent = readNumber(canonicalState, KEY_EFFECT_SPEED);
    if (percent !== undefined) {
      b.rawEntry("effectSpeed", String(percent));
    }
  }

  if (hasCapability(descriptor, KEY_MUSIC_MODE)) {
    const on = readToggle(canonicalState, KEY_MUSIC_MODE);
    if (on !== undefined) {
      b.rawEntry("musicMode", String(on));
    }
  }

  if (hasCapability(descriptor, KEY_MUSIC_EFFECT)) {
    const effect = readText(canonicalState, KEY_MUSIC_EFFECT);
    if (effect !== undefined) {
      b.rawEntry("musicEffect", effect);
    }
  }
}

export class LightMapper implements DeviceMapper {
  readonly deviceType = "Light" as const;

  matterEndpoints(device: MatterBridgeExposeDevice): readonly EndpointPlan[] {
    const descriptor = device.availabilityDescriptor;
    if (!hasCapability(descriptor, KEY_IS_ON)) {
      return [];
    }
    const member = singleRef(device.logicalDeviceId);
    const hasBrightness = hasCapability(descriptor, KEY_BRIGHTNESS);
    const hasColorTemp = hasCapability(descriptor, KEY_COLOR_TEMP);
    const hasColor = hasCapability(descriptor, KEY_COLOR);
    const bounds = hasColorTemp ? colorTempMiredsBounds(descriptor) : RGB_ONLY_CT_BOUNDS;

    if (hasColor) {
      return [
        {
          type: ExtendedColorLightDevice.with(
            ReeveOnOffServer,
            LightLevelControlServer,
            ReeveColorControlServer,
            BridgedDeviceBasicInformationServer,
            ReeveRawServer,
          ),
          member,
          defaults: {
            ...reeveRawDefaults([]),
            levelControl: { currentLevel: 1 },
            colorControl: this.#colorControlDefaults(bounds, true),
          },
        },
      ];
    }

    if (hasColorTemp) {
      const CCS = ColorControlServer.with(ColorControl.Feature.ColorTemperature);
      return [
        {
          type: ColorTemperatureLightDevice.with(
            ReeveOnOffServer,
            LightLevelControlServer,
            CCS,
            BridgedDeviceBasicInformationServer,
            ReeveRawServer,
          ),
          member,
          defaults: {
            ...reeveRawDefaults([]),
            levelControl: { currentLevel: 1 },
            colorControl: this.#colorControlDefaults(bounds, false),
          },
        },
      ];
    }

    if (hasBrightness) {
      return [
        {
          type: DimmableLightDevice.with(
            ReeveOnOffServer,
            LightLevelControlServer,
            BridgedDeviceBasicInformationServer,
            ReeveRawServer,
          ),
          member,
          defaults: { ...reeveRawDefaults([]), levelControl: { currentLevel: 1 } },
        },
      ];
    }

    return [
      {
        type: OnOffLightDevice.with(ReeveOnOffServer, BridgedDeviceBasicInformationServer, ReeveRawServer),
        member,
        defaults: { ...reeveRawDefaults([]) },
      },
    ];
  }

  #colorControlDefaults(bounds: { min: number; max: number }, withHs: boolean): Record<string, unknown> {
    const ct = {
      colorTempPhysicalMinMireds: bounds.min,
      colorTempPhysicalMaxMireds: bounds.max,
      coupleColorTempToLevelMinMireds: bounds.min,
      startUpColorTemperatureMireds: Math.round((bounds.min + bounds.max) / 2),
      colorTemperatureMireds: Math.round((bounds.min + bounds.max) / 2),
      colorMode: withHs ? 0 : 2,
      enhancedColorMode: withHs ? 0 : 2,
      remainingTime: 0,
    };
    if (!withHs) {
      return ct;
    }
    const white = rgbToXy(255, 255, 255);
    return { ...ct, currentHue: 0, currentSaturation: 0, currentX: xyToMatter(white.x), currentY: xyToMatter(white.y) };
  }

  stateToAttributes(
    _member: MemberRef,
    canonicalState: CanonicalStateFrame,
    descriptor: CapabilityAvailabilityDescriptor,
  ): StateProjection {
    const b = new StateBuilder();

    const isOnState = readToggle(canonicalState, KEY_IS_ON);
    const onOff = projectBrightness(b, canonicalState, descriptor, isOnState);
    const ctXy = projectColorTemperature(b, canonicalState, descriptor);
    projectColor(b, canonicalState, descriptor, ctXy);
    projectColorMode(b, canonicalState, descriptor);
    projectRawEntries(b, canonicalState, descriptor);

    if (onOff !== undefined) {
      b.cluster("onOff", "onOff", onOff);
    }
    return b.build();
  }

  wireCommands(ctx: CommandWiringContext): void {
    const endpoint = ctx.endpoint as Endpoint;
    const events = endpoint.events as Record<string, Record<string, { on(cb: (v: unknown) => void): void } | undefined>>;

    if (hasCapability(ctx.descriptor, KEY_BRIGHTNESS)) {
      const changed = events["levelControl"]?.["currentLevel$Changed"];
      changed?.on((value) => {
        const level = value as number | null;
        if (level === null) {
          return;
        }
        if (ctx.isEcho("levelControl", "currentLevel", level)) {
          return;
        }
        if (!gate(ctx, KEY_BRIGHTNESS)) {
          return;
        }
        ctx.publishOptimistic([{ key: KEY_BRIGHTNESS, kind: "Number", numberValue: levelToBrightness(level) }]);
      });
    }

    if (hasCapability(ctx.descriptor, KEY_COLOR_TEMP)) {
      const changed = events["colorControl"]?.["colorTemperatureMireds$Changed"];
      changed?.on((value) => {
        const mireds = value as number | null;
        if (mireds === null || mireds <= 0) {
          return;
        }
        if (ctx.isEcho("colorControl", "colorTemperatureMireds", mireds)) {
          return;
        }
        if (!gate(ctx, KEY_COLOR_TEMP)) {
          return;
        }
        ctx.publishOptimistic([{ key: KEY_COLOR_TEMP, kind: "Number", numberValue: miredsToKelvin(mireds) }]);
      });
    }

    if (hasCapability(ctx.descriptor, KEY_COLOR)) {
      const publishColor = () => {
        if (!gate(ctx, KEY_COLOR)) {
          return;
        }
        const cc = (endpoint.state as unknown as { colorControl?: { currentHue?: number; currentSaturation?: number } })
          .colorControl;
        const hue = matterHueToDegrees(cc?.currentHue ?? 0);
        const sat = matterSaturationToPercent(cc?.currentSaturation ?? 0);
        const rgb = hsvToRgb(hue, sat, 100);
        const colorValue: ColorValue = {
          red: rgb.red,
          green: rgb.green,
          blue: rgb.blue,
          model: 1,
          hue,
          saturation: sat,
        };
        ctx.publishOptimistic([{ key: KEY_COLOR, kind: "Color", colorValue }]);
      };
      const hueChanged = events["colorControl"]?.["currentHue$Changed"];
      hueChanged?.on((value) => {
        if (ctx.isEcho("colorControl", "currentHue", value)) {
          return;
        }
        publishColor();
      });
      const satChanged = events["colorControl"]?.["currentSaturation$Changed"];
      satChanged?.on((value) => {
        if (ctx.isEcho("colorControl", "currentSaturation", value)) {
          return;
        }
        publishColor();
      });

      const publishXy = (x: number, y: number) => {
        if (gate(ctx, KEY_COLOR)) {
          ctx.publishOptimistic([{ key: KEY_COLOR, kind: "Color", colorValue: xyColorValue(x, y) }]);
        }
      };
      for (const attribute of ["currentX", "currentY"]) {
        events["colorControl"]?.[`${attribute}$Changed`]?.on((value) => {
          if (ctx.isEcho("colorControl", attribute, value)) {
            return;
          }
          const cc = (endpoint.state as unknown as { colorControl: { currentX: number; currentY: number } }).colorControl;
          publishXy(matterToXy(cc.currentX), matterToXy(cc.currentY));
        });
      }

      if (!hasCapability(ctx.descriptor, KEY_COLOR_TEMP)) {
        events["colorControl"]?.["colorTemperatureMireds$Changed"]?.on((value) => {
          const xy = miredsToXy(value as number);
          if (xy !== undefined) {
            publishXy(xy[0], xy[1]);
          }
        });
      }
    }
  }
}

function gate(ctx: CommandWiringContext, key: string): boolean {
  if (isControllable(ctx.descriptor, key)) {
    return true;
  }
  console.warn("[matter-bridge] bridge.command_rejected_not_controllable", {
    endpoint: (ctx.endpoint as Endpoint).id,
    key,
  });
  return false;
}

function colorToHsv(color: ColorValue): { hueDegrees: number; saturationPercent: number } {
  if (color.hue !== undefined && color.saturation !== undefined) {
    return { hueDegrees: color.hue, saturationPercent: color.saturation };
  }
  const hsv = rgbToHsv(color.red, color.green, color.blue);
  return { hueDegrees: hsv.hueDegrees, saturationPercent: hsv.saturationPercent };
}

function colorToXy(color: ColorValue): { x: number; y: number } {
  if (color.x !== undefined && color.y !== undefined) {
    return { x: color.x, y: color.y };
  }
  const hsv = colorToHsv(color);
  const rgb = hsvToRgb(hsv.hueDegrees, hsv.saturationPercent, 100);
  return rgbToXy(rgb.red, rgb.green, rgb.blue);
}

function xyColorValue(x: number, y: number): ColorValue {
  const rgb = xyToRgb(x, y);
  return { red: rgb.red, green: rgb.green, blue: rgb.blue, model: 2, x, y };
}

function colorModeToMatter(mode: string | undefined): number | undefined {
  switch (mode) {
    case "hs":
    case "rgb":
      return 0;
    case "xy":
      return 1;
    case "color_temp":
    case "ct":
      return 2;
    default:
      return undefined;
  }
}

export const lightMapper = new LightMapper();
