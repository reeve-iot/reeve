import type { Alert } from '../../contracts/alertContracts'
import type { SystemStatusReplica, systemPluginsDetailSchema, systemSecretsDetailSchema, systemWorkloadsDetailSchema } from '../../contracts/generated/ops'
import type { z } from 'zod'
import { replicaFailure, replicaRefusal } from './replicaFacts'

type PluginsDetail = z.infer<typeof systemPluginsDetailSchema>
type SecretsDetail = z.infer<typeof systemSecretsDetailSchema>
type WorkloadsDetail = z.infer<typeof systemWorkloadsDetailSchema>

export const isProviderHealthy = (status: string) => status.toLowerCase() === 'healthy'

export const alertsOfReplica = (alerts: readonly Alert[], replica: SystemStatusReplica) => alerts.filter((alert) =>
  alert.parameters.replica === replica.replicaId
  && ((alert.kind === 'cluster.safe_mode' && replica.safeMode === true) || (alert.kind === 'cluster.boot_failing' && replicaFailure(replica) !== null)
    || (alert.kind === 'cluster.start_refused' && replicaRefusal(replica) !== null)))

export const alertsOfFault = (alerts: readonly Alert[], instanceId: string) =>
  alerts.filter((alert) => alert.kind === 'plugin.load_fault' && alert.parameters.pluginInstanceId === instanceId)

export const alertsOfUnhealthy = (alerts: readonly Alert[], issue: { readonly cause: string, readonly instanceId: string }) =>
  issue.cause === 'Pool' ? alertsOfFault(alerts, issue.instanceId) : []

export const alertsOfSecretWait = (alerts: readonly Alert[], instanceId: string) =>
  alerts.filter((alert) => alert.kind === 'plugin.secret_unreadable' && alert.parameters.pluginInstanceId === instanceId)

export const alertsOfProvider = (alerts: readonly Alert[], providerId: string) =>
  alerts.filter((alert) => alert.kind === 'secrets.provider_unhealthy' && alert.parameters.providerId === providerId)

export const alertsOfUnresolvedReferences = (alerts: readonly Alert[]) => alerts.filter((alert) => alert.kind === 'secrets.references_unresolved')

export const alertsOfVolumesAwaitingDecision = (alerts: readonly Alert[]) => alerts.filter((alert) => alert.kind === 'workload.volumes_awaiting_decision')

export function firstComeMarks() {
  const marked = new Set<string>()
  return (alerts: readonly Alert[]) => alerts.filter((alert) => !marked.has(alert.id) && !!marked.add(alert.id))
}

export const unclaimedByReplicas = (alerts: readonly Alert[], replicas: readonly SystemStatusReplica[]) =>
  alerts.filter((alert) => !replicas.some((replica) => alertsOfReplica([alert], replica).length > 0))

export const unclaimedByPlugins = (alerts: readonly Alert[], detail: PluginsDetail | null) =>
  alerts.filter((alert) => !detail || !(
    detail.faults.some((fault) => alertsOfFault([alert], fault.instanceId).length > 0)
    || (detail.unhealthy ?? []).some((issue) => alertsOfUnhealthy([alert], issue).length > 0)
    || detail.waitingForSecrets.some((wait) => alertsOfSecretWait([alert], wait.instanceId).length > 0)))

export const unclaimedBySecrets = (alerts: readonly Alert[], detail: SecretsDetail | null) =>
  alerts.filter((alert) => !detail || !(
    detail.providers.some((provider) => !isProviderHealthy(provider.status) && alertsOfProvider([alert], provider.providerId).length > 0)
    || (detail.unresolvedSecretReferences > 0 && alertsOfUnresolvedReferences([alert]).length > 0)))

export const unclaimedByWorkloads = (alerts: readonly Alert[], detail: WorkloadsDetail | null) =>
  alerts.filter((alert) => !detail || !(detail.volumesAwaitingDecision > 0 && alertsOfVolumesAwaitingDecision([alert]).length > 0))
