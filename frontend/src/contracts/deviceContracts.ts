import { z } from 'zod'
import { canonicalStateMapSchema, capabilityAvailabilityDescriptorSchema } from './capabilityAvailability'
import {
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
  availabilityDescriptor: capabilityAvailabilityDescriptorSchema.nullable().optional(),
  canonicalState: canonicalStateMapSchema.nullable().optional(),
  sourceAvailabilityDescriptor: capabilityAvailabilityDescriptorSchema.nullable().optional(),
  sourceCanonicalState: canonicalStateMapSchema.nullable().optional(),
})
export type DeviceStateChangedEvent = z.infer<typeof deviceStateChangedEventSchema>
