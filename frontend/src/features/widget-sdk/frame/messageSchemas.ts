import { z } from 'zod'
import type { FrameMessage, HelloMessage } from './messages'

const n = z.number().int().nonnegative()

const action = z.strictObject({
  kind: z.literal('deviceCommand'),
  deviceId: z.string(),
  form: z.literal('byValue'),
  values: z.record(z.string(), z.unknown()),
})

const question = z.strictObject({
  kind: z.literal('history'),
  deviceId: z.string(),
  key: z.string().optional(),
  range: z
    .strictObject({
      fromUtc: z.string().optional(),
      toUtc: z.string().optional(),
      limit: z.number().int().positive().optional(),
    })
    .optional(),
})

export const helloSchema: z.ZodType<HelloMessage> = z.strictObject({ type: z.literal('reeve:hello') })

export const frameMessageSchema: z.ZodType<FrameMessage> = z.discriminatedUnion('type', [
  z.strictObject({
    type: z.literal('watch'),
    n,
    ref: z.strictObject({ kind: z.literal('device'), id: z.string() }),
    key: z.string().optional(),
  }),
  z.strictObject({ type: z.literal('stop'), n }),
  z.strictObject({ type: z.literal('act'), n, action }),
  z.strictObject({ type: z.literal('query'), n, question }),
  z.strictObject({
    type: z.literal('log'),
    level: z.enum(['debug', 'info', 'warn', 'error']),
    message: z.unknown(),
  }),
  z.strictObject({ type: z.literal('height'), height: z.number().nonnegative() }),
])
