import { z } from 'zod'

export { guidSchema } from './generated/primitives'

export const relaxedGuidSchema = z.string().regex(/^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$/i);
export const isoDateTimeSchema = z.string().min(1).nullable()

export const optionalIsoDateTimeSchema = z.string().min(1).optional()

export const nullableStringSchema = z.string().nullable()
export const problemDetailsSchema = z.object({
  title: z.string().nullable().optional(),
  detail: z.string().nullable().optional(),
  status: z.number().nullable().optional(),
}).passthrough()

export type ProblemDetails = z.infer<typeof problemDetailsSchema>
