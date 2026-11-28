import { z } from 'zod'
import {
  createEgressAllowlistRequestSchema as createEgressAllowlistRequestWireSchema,
  egressAllowlistEntryInputSchema as egressAllowlistEntryInputWireSchema,
  egressAllowlistEntryResponseSchema as egressAllowlistEntryResponseWireSchema,
} from './generated/plugins'

export const egressAllowlistEntryKindSchema = z.enum(['Host', 'PrivateHost', 'IpAddress'])
export const egressAllowlistSourceSchema = z.enum(['config', 'db'])

export const egressAllowlistEntryResponseSchema = egressAllowlistEntryResponseWireSchema.extend({
  kind: egressAllowlistEntryKindSchema,
  source: egressAllowlistSourceSchema,
})
export const egressAllowlistEntryListSchema = z.array(egressAllowlistEntryResponseSchema)

export const egressAllowlistEntryInputSchema = egressAllowlistEntryInputWireSchema.extend({
  kind: egressAllowlistEntryKindSchema,
  pattern: egressAllowlistEntryInputWireSchema.shape.pattern.min(1),
})

export const createEgressAllowlistRequestSchema = createEgressAllowlistRequestWireSchema.extend({
  entries: z.array(egressAllowlistEntryInputSchema).min(1),
})

export type EgressAllowlistEntryKind = z.infer<typeof egressAllowlistEntryKindSchema>
export type EgressAllowlistSource = z.infer<typeof egressAllowlistSourceSchema>
export type EgressAllowlistEntryResponse = z.infer<typeof egressAllowlistEntryResponseSchema>
export type EgressAllowlistEntryInput = z.infer<typeof egressAllowlistEntryInputSchema>
export type CreateEgressAllowlistRequest = z.infer<typeof createEgressAllowlistRequestSchema>
