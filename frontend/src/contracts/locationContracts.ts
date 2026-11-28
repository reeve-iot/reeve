import { z } from 'zod'

const deviceKindValues = ['Phone', 'Car', 'Wearable', 'GpsTracker', 'External'] as const

const deviceKindNameSchema = z.enum(deviceKindValues)
const deviceKindOrdinalSchema = z.number().int().min(0).max(deviceKindValues.length - 1)
  .transform((value) => deviceKindValues[value])

export const deviceKindSchema = z.union([deviceKindNameSchema, deviceKindOrdinalSchema])

export type DeviceKind = z.infer<typeof deviceKindSchema>

export const UNLABELLED_REPORTER = '__unlabelled__'
