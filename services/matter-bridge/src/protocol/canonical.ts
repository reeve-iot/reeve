export type DeviceType =
  | "Switch"
  | "Light"
  | "Outlet"
  | "Sensor"
  | "Climate"
  | "Cover"
  | "Lock"
  | "Fan"
  | "SmokeCoDetector"
  | "GasDetector"
  | "Valve"
  | "Coordinator"
  | "Siren"
  | "Humidifier"
  | "WaterHeater"
  | "Vacuum"
  | "SceneController"
  | "MediaPlayer"
  | "AlarmControlPanel"
  | "Unknown"
  | "Camera"
  | "Chime"
  | "Appliance"
  | "AirPurifier"
  | "EvCharger";

export type CapabilityKind =
  | "Toggle"
  | "Enum"
  | "Number"
  | "Text"
  | "Color"
  | "Channel"
  | "OpenEnum"
  | "TokenSet";

export type ColorModel = 0 | 1 | 2;

export const ColorModel = {
  Rgb: 0,
  HueSaturation: 1,
  Xy: 2,
} as const satisfies Record<string, ColorModel>;

export type UnmappedPropertyValueType =
  | "String"
  | "Number"
  | "Boolean"
  | "Json"
  | "Enum";

export interface ColorValue {
  red: number;
  green: number;
  blue: number;
  model: ColorModel;
  hue?: number;
  saturation?: number;
  x?: number;
  y?: number;
  white?: number;
  warmWhite?: number;
  coldWhite?: number;
}

export interface CanonicalCapabilityStateValue {
  kind: CapabilityKind;
  toggle?: boolean;
  number?: number;
  text?: string;
  color?: ColorValue;
  tokens?: readonly string[];
}

export interface ChannelLabel {
  index: number;
  label: string;
}

export interface ChannelDeclaration {
  number: number;
  sourceId?: string | null;
  label: string;
  controllable: boolean;
}

export function resolveChannels(capability: Pick<CapabilityAvailability, "channels" | "channelLabels" | "controllable">): readonly ChannelDeclaration[] {
  const channels = capability.channels && capability.channels.length > 0 ? capability.channels : (capability.channelLabels ?? []).map(({ index, label }) => ({
    number: index, label, controllable: capability.controllable,
  }));
  const seen = new Set<number>();
  return channels.filter((channel) => {
    if (seen.has(channel.number)) return false;
    seen.add(channel.number);
    return true;
  });
}

export interface CapabilityOption {
  token: string;
  sourceId?: string | null;
  semantics?: readonly string[] | null;
}

export interface CapabilityAvailability {
  key: string;
  kind: CapabilityKind;
  controllable: boolean;
  label: string;
  allowedTokens?: readonly string[];
  unit?: string;
  min?: number;
  max?: number;
  step?: number;
  channelLabels?: readonly ChannelLabel[];
  channels?: readonly ChannelDeclaration[] | null;
  isCritical: boolean;
  options?: readonly CapabilityOption[] | null;
}

export interface CapabilityAvailabilityDescriptor {
  deviceType: DeviceType;
  capabilities: readonly CapabilityAvailability[];
}

export interface CanonicalUnmappedProperty {
  key: string;
  valueType: UnmappedPropertyValueType;
  currentValue: string | null;
  displayName?: string;
  allowedValues?: readonly string[];
  writable: boolean;
  unit?: string;
  description?: string;
}

export interface DeviceCommandValue {
  key: string;
  kind: CapabilityKind;
  boolValue?: boolean;
  tokenValue?: string;
  numberValue?: number;
  textValue?: string;
  colorValue?: ColorValue;
  tokensValue?: readonly string[];
}

export interface CanonicalDeviceCommandRequest {
  deviceType: DeviceType;
  values: readonly DeviceCommandValue[];
}
