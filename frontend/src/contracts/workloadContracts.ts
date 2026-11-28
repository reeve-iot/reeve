import { z } from 'zod'
import {
  registryMirrorSchema,
  workloadPreflightCheckSchema as workloadPreflightCheckWireSchema,
  workloadPreflightPreviewResponseSchema as workloadPreflightPreviewResponseWireSchema,
  workloadPreflightProjectionSchema as workloadPreflightProjectionWireSchema,
  workloadReferenceRolloutItemSchema as workloadReferenceRolloutItemWireSchema,
  workloadReferenceRolloutPendingResponseSchema as workloadReferenceRolloutPendingResponseWireSchema,
} from './generated/workloads'
import { workloadProviderSchema } from './workloadProvider'

export const preflightSeveritySchema = z.enum(['info', 'warning', 'error'])
export type PreflightSeverity = z.infer<typeof preflightSeveritySchema>

export const workloadPreflightCheckSchema = workloadPreflightCheckWireSchema.extend({ severity: preflightSeveritySchema })
export type WorkloadPreflightCheck = z.infer<typeof workloadPreflightCheckSchema>

export const workloadPreflightProjectionSchema = workloadPreflightProjectionWireSchema.extend({
  checks: z.array(workloadPreflightCheckSchema),
})
export type WorkloadPreflightProjection = z.infer<typeof workloadPreflightProjectionSchema>

export const workloadPreflightPreviewResponseSchema = workloadPreflightPreviewResponseWireSchema.extend({
  workloads: z.array(workloadPreflightProjectionSchema),
})
export type WorkloadPreflightPreviewResponse = z.infer<typeof workloadPreflightPreviewResponseSchema>

export const workloadReferenceRolloutItemSchema = workloadReferenceRolloutItemWireSchema.extend({
  state: z.enum(['AwaitingApproval', 'ApprovalStateUnavailable', 'ResolutionFailed']),
})
export type WorkloadReferenceRolloutItem = z.infer<typeof workloadReferenceRolloutItemSchema>

export const workloadReferenceRolloutPendingResponseSchema = workloadReferenceRolloutPendingResponseWireSchema.extend({
  items: z.array(workloadReferenceRolloutItemSchema),
})
export type WorkloadReferenceRolloutPendingResponse = z.infer<typeof workloadReferenceRolloutPendingResponseSchema>

export const kubernetesConnectionModeSchema = z.enum(['inCluster', 'remoteKubeconfig'])
export type KubernetesConnectionMode = z.infer<typeof kubernetesConnectionModeSchema>

export const kubernetesProviderSettingsSchema = z.object({
  namespace: z.string().nullable().optional(),
  connectionMode: kubernetesConnectionModeSchema.optional(),
  kubeconfig: z.string().nullable().optional(),
  kubeconfigContext: z.string().nullable().optional(),
  defaultStorageClassName: z.string().nullable().optional(),
  imagePullSecretName: z.string().nullable().optional(),
  allowUnsupportedOverrides: z.boolean().optional(),
  gatewayUrl: z.string().nullable().optional(),
}).passthrough()
export type KubernetesProviderSettings = z.infer<typeof kubernetesProviderSettingsSchema>

export const registryCredentialSchema = z.object({
  hostPattern: z.string(),
  username: z.string(),
  token: z.string(),
  authType: z.string().optional(),
}).passthrough()
export type RegistryCredential = z.infer<typeof registryCredentialSchema>

export const dockerProviderSettingsSchema = z.object({
  socketUri: z.string().nullable().optional(),
  networkName: z.string().nullable().optional(),
  volumeNamePrefix: z.string().nullable().optional(),
  gatewayUrl: z.string().nullable().optional(),
  registryCredentials: z.array(registryCredentialSchema).optional(),
}).passthrough()
export type DockerProviderSettings = z.infer<typeof dockerProviderSettingsSchema>

export const manualProviderSettingsSchema = z.object({
  externalGatewayUrl: z.string().nullable().optional(),
}).passthrough()
export type ManualProviderSettings = z.infer<typeof manualProviderSettingsSchema>

export const workloadOrchestratorSettingsWritableSchema = z.object({
  provider: workloadProviderSchema.nullable().optional(),
  mirrors: z.array(registryMirrorSchema).optional(),
  reconciliationPaused: z.boolean().optional(),
  allowUnpinnedImages: z.boolean().optional(),
  providers: z
    .object({
      kubernetes: kubernetesProviderSettingsSchema.optional(),
      docker: dockerProviderSettingsSchema.optional(),
      manual: manualProviderSettingsSchema.optional(),
    })
    .catchall(z.unknown())
    .optional(),
}).passthrough()
export type WorkloadOrchestratorSettingsWritable = z.infer<typeof workloadOrchestratorSettingsWritableSchema>

export type WorkloadProviderEntry = Record<string, unknown>

export const workloadSettingsRefusalCodeSchema = z.enum(['provider_switch_blocked', 'provider_in_use'])
export type WorkloadSettingsRefusalCode = z.infer<typeof workloadSettingsRefusalCodeSchema>

const wireEnum = z.union([z.number().int(), z.string()])

export const adoptableResourceSchema = z.object({
  kind: wireEnum,
  isPersistentVolumeClaim: z.boolean().optional(),
  name: z.string(),
  labels: z.record(z.string(), z.string()).optional(),
  annotations: z.record(z.string(), z.string()).optional(),
  image: z.string().nullable().optional(),
  instanceLabel: z.string().optional(),
  installationLabel: z.string().nullable().optional(),
  isOperatorManaged: z.boolean().optional(),
}).passthrough()
export type AdoptableResource = z.infer<typeof adoptableResourceSchema>

export const adoptionCandidateSchema = z.object({
  instanceLabel: z.string(),
  class: wireEnum,
  installationLabel: z.string().nullable().optional(),
  resources: z.array(adoptableResourceSchema),
}).passthrough()
export type AdoptionCandidate = z.infer<typeof adoptionCandidateSchema>

export const adoptionResultSchema = z.object({
  outcome: wireEnum,
  adoptedObjectNames: z.array(z.string()).optional(),
  adoptedPvcNames: z.array(z.string()).optional(),
  failures: z.array(z.string()).optional(),
  message: z.string().nullable().optional(),
}).passthrough()
export type AdoptionResult = z.infer<typeof adoptionResultSchema>

export function adoptionClassName(value: number | string): 'ForeignInstallation' | 'ManualManaged' | string {
  if (value === 0 || value === 'ForeignInstallation') return 'ForeignInstallation'
  if (value === 1 || value === 'ManualManaged') return 'ManualManaged'
  return String(value)
}

export function adoptionOutcomeName(
  value: number | string,
): 'Adopted' | 'EvidenceNotVerified' | 'ProviderUnreachable' | 'Error' | string {
  if (value === 0 || value === 'Adopted') return 'Adopted'
  if (value === 1 || value === 'EvidenceNotVerified') return 'EvidenceNotVerified'
  if (value === 2 || value === 'ProviderUnreachable') return 'ProviderUnreachable'
  if (value === 3 || value === 'Error') return 'Error'
  return String(value)
}

export const workloadOrphanSchema = z.object({
  instanceId: z.string(),
  containerNames: z.array(z.string()),
  containerIds: z.array(z.string()),
  pluginTypeId: z.string().nullable().optional(),
  workloadId: z.string().nullable().optional(),
  foreignInstallationId: z.string().nullable().optional(),
  isForeign: z.boolean(),
})
export type WorkloadOrphan = z.infer<typeof workloadOrphanSchema>

export const workloadOrphanListSchema = z.array(workloadOrphanSchema)

export const workloadOrphanPurgeResultSchema = z.object({
  instanceId: z.string(),
  removedContainers: z.number(),
})
