import { z } from 'zod'
import {
  systemCertificatesDetailSchema,
  systemClusterDetailSchema,
  systemGatewayDetailSchema,
  systemKeyRingSchema,
  systemPluginsDetailSchema,
  systemSecretsDetailSchema,
  systemStatusBoxSchema as systemStatusBoxWireSchema,
  systemStatusResponseSchema as systemStatusResponseWireSchema,
  systemWorkloadsDetailSchema,
} from './generated/ops'

export const systemStatusDetailSchema = z.union([
  systemClusterDetailSchema, systemPluginsDetailSchema, systemSecretsDetailSchema, systemWorkloadsDetailSchema,
  systemCertificatesDetailSchema, systemGatewayDetailSchema, systemKeyRingSchema,
])

export const systemStatusBoxSchema = systemStatusBoxWireSchema.extend({
  state: z.enum(['Ok', 'Attention', 'Unavailable', 'Information']),
  detail: systemStatusDetailSchema.nullish(),
})

export const systemStatusResponseSchema = systemStatusResponseWireSchema.extend({ boxes: z.array(systemStatusBoxSchema) })

export type SystemStatusBox = z.infer<typeof systemStatusBoxSchema>
export type SystemStatusResponse = z.infer<typeof systemStatusResponseSchema>
