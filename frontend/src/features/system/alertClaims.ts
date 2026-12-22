import type { Alert } from '../../contracts/alertContracts'
import type { systemPluginsDetailSchema, systemSecretsDetailSchema, systemWorkloadsDetailSchema } from '../../contracts/generated/ops'
import type { z } from 'zod'

type PluginsDetail = z.infer<typeof systemPluginsDetailSchema>
type SecretsDetail = z.infer<typeof systemSecretsDetailSchema>
type WorkloadsDetail = z.infer<typeof systemWorkloadsDetailSchema>

export const isProviderHealthy = (status: string) => status.toLowerCase() === 'healthy'

export const alertsOfFault = (alerts: readonly Alert[], instanceId: string) =>
  alerts.filter((alert) => alert.kind === 'plugin.load_fault' && alert.parameters.pluginInstanceId === instanceId)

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

export const unclaimedByPlugins = (alerts: readonly Alert[], detail: PluginsDetail | null) =>
  alerts.filter((alert) => !detail || !(
    detail.faults.some((fault) => alertsOfFault([alert], fault.instanceId).length > 0)
    || detail.waitingForSecrets.some((wait) => alertsOfSecretWait([alert], wait.instanceId).length > 0)))

export const unclaimedBySecrets = (alerts: readonly Alert[], detail: SecretsDetail | null) =>
  alerts.filter((alert) => !detail || !(
    detail.providers.some((provider) => !isProviderHealthy(provider.status) && alertsOfProvider([alert], provider.providerId).length > 0)
    || (detail.unresolvedSecretReferences > 0 && alertsOfUnresolvedReferences([alert]).length > 0)))

export const unclaimedByWorkloads = (alerts: readonly Alert[], detail: WorkloadsDetail | null) =>
  alerts.filter((alert) => !detail || !(detail.volumesAwaitingDecision > 0 && alertsOfVolumesAwaitingDecision([alert]).length > 0))
