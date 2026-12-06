import { z } from 'zod'
import {
  canonicalCapabilityStateValueSchema as canonicalCapabilityStateValueWireSchema,
  CanonicalColorModel,
  canonicalColorValueSchema,
  canonicalDeviceCommandRequestSchema as canonicalDeviceCommandRequestWireSchema,
  canonicalDeviceTypeSchema,
  capabilityAvailabilityDescriptorSchema as capabilityAvailabilityDescriptorWireSchema,
  capabilityAvailabilitySchema as capabilityAvailabilityWireSchema,
  capabilityKindSchema,
  deviceCommandValueSchema as deviceCommandValueWireSchema,
  type CanonicalDeviceType as CanonicalDeviceTypeName,
  type CapabilityKind as CapabilityKindName,
} from './generated/devices'

export const CapabilityKind = capabilityKindSchema.enum
export type CapabilityKind = CapabilityKindName

export const CanonicalDeviceType = canonicalDeviceTypeSchema.enum
export type CanonicalDeviceType = CanonicalDeviceTypeName

const capabilityAvailabilityBaseSchema = capabilityAvailabilityWireSchema.pick({
  key: true,
  controllable: true,
  label: true,
  isCritical: true,
})
const tokenCapabilityShape = capabilityAvailabilityWireSchema.pick({ allowedTokens: true, options: true }).shape

export const capabilityAvailabilitySchema = z.discriminatedUnion('kind', [
  capabilityAvailabilityBaseSchema.extend({ kind: z.literal(CapabilityKind.Toggle) }),
  capabilityAvailabilityBaseSchema.extend({ kind: z.literal(CapabilityKind.Enum), ...tokenCapabilityShape }),
  capabilityAvailabilityBaseSchema.extend({
    kind: z.literal(CapabilityKind.Number),
    ...capabilityAvailabilityWireSchema.pick({ unit: true, min: true, max: true, step: true }).shape,
  }),
  capabilityAvailabilityBaseSchema.extend({ kind: z.literal(CapabilityKind.Text) }),
  capabilityAvailabilityBaseSchema.extend({ kind: z.literal(CapabilityKind.Color) }),
  capabilityAvailabilityBaseSchema.extend({
    kind: z.literal(CapabilityKind.Channel),
    ...capabilityAvailabilityWireSchema.pick({ channelLabels: true, channels: true }).shape,
  }),
  capabilityAvailabilityBaseSchema.extend({ kind: z.literal(CapabilityKind.OpenEnum), ...tokenCapabilityShape }),
  capabilityAvailabilityBaseSchema.extend({ kind: z.literal(CapabilityKind.TokenSet), ...tokenCapabilityShape }),
])
export type CapabilityAvailability = z.infer<typeof capabilityAvailabilitySchema>

export const capabilityAvailabilityDescriptorSchema = capabilityAvailabilityDescriptorWireSchema.extend({
  capabilities: z.array(capabilityAvailabilitySchema),
})
export type CapabilityAvailabilityDescriptor = z.infer<typeof capabilityAvailabilityDescriptorSchema>

const stateValue = canonicalCapabilityStateValueWireSchema

export const canonicalCapabilityStateValueSchema = z.discriminatedUnion('kind', [
  stateValue.pick({ toggle: true }).extend({ kind: z.literal(CapabilityKind.Toggle) }),
  stateValue.pick({ number: true }).extend({ kind: z.literal(CapabilityKind.Number) }),
  stateValue.pick({ text: true }).extend({ kind: z.literal(CapabilityKind.Enum) }),
  stateValue.pick({ text: true }).extend({ kind: z.literal(CapabilityKind.Text) }),
  stateValue.pick({ text: true }).extend({ kind: z.literal(CapabilityKind.OpenEnum) }),
  stateValue.pick({ tokens: true }).extend({ kind: z.literal(CapabilityKind.TokenSet) }),
  stateValue.pick({ color: true }).extend({ kind: z.literal(CapabilityKind.Color) }),
])
export type CanonicalCapabilityStateValue = z.infer<typeof canonicalCapabilityStateValueSchema>

export const canonicalStateMapSchema = z.record(
  z.string(),
  canonicalCapabilityStateValueSchema.nullable(),
)
export type CanonicalStateMap = z.infer<typeof canonicalStateMapSchema>

const colorChannelSchema = z.number().int().min(0).max(255)

export const canonicalCommandColorSchema = canonicalColorValueSchema.extend({
  red: colorChannelSchema,
  green: colorChannelSchema,
  blue: colorChannelSchema,
  model: canonicalColorValueSchema.shape.model.default(CanonicalColorModel.Rgb),
})
export type CanonicalCommandColor = z.infer<typeof canonicalCommandColorSchema>

export const deviceCommandValueSchema = deviceCommandValueWireSchema.extend({
  key: z.string().min(1),
  boolValue: z.boolean().optional(),
  tokenValue: z.string().optional(),
  numberValue: z.number().optional(),
  textValue: z.string().optional(),
  tokensValue: z.array(z.string()).optional(),
  colorValue: canonicalCommandColorSchema.optional(),
})
export type DeviceCommandValue = z.infer<typeof deviceCommandValueSchema>

export const canonicalDeviceCommandRequestSchema = canonicalDeviceCommandRequestWireSchema.extend({
  values: z.array(deviceCommandValueSchema).min(1),
})
export type CanonicalDeviceCommandRequest = z.infer<typeof canonicalDeviceCommandRequestSchema>

export function canonicalToggle(key: string, value: boolean): DeviceCommandValue {
  return { key, kind: CapabilityKind.Toggle, boolValue: value }
}

export function canonicalEnum(key: string, token: string): DeviceCommandValue {
  return { key, kind: CapabilityKind.Enum, tokenValue: token }
}

export function canonicalNumber(key: string, value: number): DeviceCommandValue {
  return { key, kind: CapabilityKind.Number, numberValue: value }
}

export function canonicalText(key: string, value: string): DeviceCommandValue {
  return { key, kind: CapabilityKind.Text, textValue: value }
}

export function canonicalOpenEnum(key: string, value: string): DeviceCommandValue {
  return { key, kind: CapabilityKind.OpenEnum, textValue: value }
}

export function canonicalTokenSet(key: string, tokens: string[]): DeviceCommandValue {
  return { key, kind: CapabilityKind.TokenSet, tokensValue: tokens }
}

export type CanonicalColorSpace =
  | { model: typeof CanonicalColorModel.Rgb }
  | { model: typeof CanonicalColorModel.HueSaturation; hue: number; saturation: number }
  | { model: typeof CanonicalColorModel.Xy; x: number; y: number }

const DEFAULT_COLOR_SPACE: CanonicalColorSpace = { model: CanonicalColorModel.Rgb }

export function canonicalColor(
  key: string,
  rgb: { red: number; green: number; blue: number },
  space: CanonicalColorSpace = DEFAULT_COLOR_SPACE,
): DeviceCommandValue {
  const base = { red: rgb.red, green: rgb.green, blue: rgb.blue }
  const colorValue: CanonicalCommandColor =
    space.model === CanonicalColorModel.HueSaturation
      ? { ...base, model: space.model, hue: space.hue, saturation: space.saturation }
      : space.model === CanonicalColorModel.Xy
        ? { ...base, model: space.model, x: space.x, y: space.y }
        : { ...base, model: CanonicalColorModel.Rgb }

  return { key, kind: CapabilityKind.Color, colorValue }
}
