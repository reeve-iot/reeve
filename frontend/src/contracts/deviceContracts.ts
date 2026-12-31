import { z } from 'zod'
import { canonicalStateMapSchema, capabilityAvailabilityDescriptorSchema } from './capabilityAvailability'
import {
  deviceDefinitionChangedEventSchema as deviceDefinitionChangedEventWireSchema,
  deviceSourceDefinitionSchema as deviceSourceDefinitionWireSchema,
  deviceSourceStateChangedEventSchema as deviceSourceStateChangedEventWireSchema,
  deviceStateChangedEventSchema as deviceStateChangedEventWireSchema,
  unmappedPropertyResponseSchema as unmappedPropertyResponseWireSchema,
  unmappedPropertyValueTypeSchema,
} from './generated/devices'

export const deviceStateSchema = z.record(z.string(), z.unknown())

export const unmappedPropertyResponseSchema = unmappedPropertyResponseWireSchema.extend({
  valueType: unmappedPropertyValueTypeSchema,
  currentValue: z.union([z.string(), z.number(), z.boolean(), z.null()]),
})
export type UnmappedPropertyResponse = z.infer<typeof unmappedPropertyResponseSchema>

export const deviceStateChangedEventSchema = deviceStateChangedEventWireSchema.extend({
  state: deviceStateSchema.nullable(),
  sourceState: deviceStateSchema.nullable().optional(),
  canonicalState: canonicalStateMapSchema.nullable().optional(),
  sourceCanonicalState: canonicalStateMapSchema.nullable().optional(),
})
export type DeviceStateChangedEvent = z.infer<typeof deviceStateChangedEventSchema>

export const deviceSourceStateChangedEventSchema = deviceSourceStateChangedEventWireSchema.extend({
  state: deviceStateSchema.nullable(),
  canonicalState: canonicalStateMapSchema.nullable().optional(),
})
export type DeviceSourceStateChangedEvent = z.infer<typeof deviceSourceStateChangedEventSchema>

export const deviceDefinitionChangedEventSchema = deviceDefinitionChangedEventWireSchema.extend({
  availabilityDescriptor: capabilityAvailabilityDescriptorSchema.nullable().optional(),
  sources: z.array(
    deviceSourceDefinitionWireSchema.extend({
      availabilityDescriptor: capabilityAvailabilityDescriptorSchema.nullable().optional(),
    }),
  ),
})
export type DeviceDefinitionChangedEvent = z.infer<typeof deviceDefinitionChangedEventSchema>
