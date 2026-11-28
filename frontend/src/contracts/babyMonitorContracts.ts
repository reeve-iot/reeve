import { z } from 'zod'
import {
  babyMonitorProfileRequestSchema as babyMonitorProfileRequestWireSchema,
  babyMonitorSoundOverrideSchema,
} from './generated/home'

export const babyMonitorSoundOverrideRequestSchema = babyMonitorSoundOverrideSchema.extend({
  count: z.number().int().min(1).max(20),
  windowSeconds: z.number().int().min(1).max(300),
  minConfidence: z.number().min(0).max(1),
}).superRefine((data, ctx) => {
  const max = Math.ceil(data.windowSeconds / 2)
  if (data.count > max) {
    ctx.addIssue({
      code: 'custom',
      path: ['count'],
      message: `At most ${max} detections fit in ${data.windowSeconds} s`,
    })
  }
})

export const babyMonitorProfileRequestSchema = babyMonitorProfileRequestWireSchema.extend({
  soundClasses: z.array(z.string().max(64)).max(20),
  soundOverride: babyMonitorSoundOverrideRequestSchema.nullable().optional(),
})

export type BabyMonitorProfileRequest = z.infer<typeof babyMonitorProfileRequestSchema>
