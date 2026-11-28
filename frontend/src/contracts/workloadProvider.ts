import { z } from 'zod'

export const workloadProviderSchema = z.string().max(32).regex(/^[a-z0-9][a-z0-9._-]*$/)
export type WorkloadProvider = z.infer<typeof workloadProviderSchema>
