import { z } from 'zod'
import {
  deviceModelDeltaSchema as deviceModelDeltaWireSchema,
  deviceModelEventSchema as deviceModelEventWireSchema,
} from './generated/devices'

export const deviceModelDeltaSchema = deviceModelDeltaWireSchema.extend({
  category: z.enum(['Additive', 'Breaking']),
})
export type DeviceModelDelta = z.infer<typeof deviceModelDeltaSchema>

export const deviceModelEventSchema = deviceModelEventWireSchema.extend({
  classification: z.enum(['None', 'Additive', 'Breaking', 'Mixed']),
  deltas: z.array(deviceModelDeltaSchema),
})
export type DeviceModelEvent = z.infer<typeof deviceModelEventSchema>

export const deviceModelEventListSchema = z.array(deviceModelEventSchema)
