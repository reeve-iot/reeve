import { z } from 'zod'
import { guidSchema } from './primitives'

export const diagnosticsViewDescriptorSchema = z.object({
  componentKind: z.string(),
  payload: z.string(),
}).loose()

export type DiagnosticsViewDescriptor = z.infer<typeof diagnosticsViewDescriptorSchema>

export const pluginDiagnosticsResponseSchema = z.object({
  pluginTypeId: z.string(),
  displayName: z.string(),
  version: z.string().nullable().optional(),
  instanceId: guidSchema,
  currentHealth: z.string(),
  faultedReason: z.string().nullable().optional(),
  healthReplicaId: z.string().nullable().optional(),
  view: diagnosticsViewDescriptorSchema.nullable().optional(),
}).loose()

export type PluginDiagnosticsResponse = z.infer<typeof pluginDiagnosticsResponseSchema>
