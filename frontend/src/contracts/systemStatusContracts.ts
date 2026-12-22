import { z } from 'zod'
import {
  systemCertificatesDetailSchema,
  systemGatewayDetailSchema,
  systemKeyRingSchema,
  systemPluginsDetailSchema,
  systemReplicasDetailSchema,
  systemSecretsDetailSchema,
  systemStatusBoxSchema as systemStatusBoxWireSchema,
  systemStatusResponseSchema as systemStatusResponseWireSchema,
  systemWorkloadsDetailSchema,
} from './generated/ops'

export const SystemReplicaErrorCodes = {
  NotRunning: 'REPLICA_NOT_RUNNING',
  NoAnswer: 'REPLICA_NO_ANSWER',
} as const

export const systemStatusDetailSchema = z.union([
  systemReplicasDetailSchema, systemPluginsDetailSchema, systemSecretsDetailSchema, systemWorkloadsDetailSchema,
  systemCertificatesDetailSchema, systemGatewayDetailSchema, systemKeyRingSchema,
])

export const systemStatusBoxSchema = systemStatusBoxWireSchema.extend({
  state: z.enum(['Ok', 'Attention', 'Unavailable', 'Information']),
  detail: systemStatusDetailSchema.nullish(),
})

export const systemStatusResponseSchema = systemStatusResponseWireSchema.extend({ boxes: z.array(systemStatusBoxSchema) })

export type SystemStatusBox = z.infer<typeof systemStatusBoxSchema>
export type SystemStatusResponse = z.infer<typeof systemStatusResponseSchema>
