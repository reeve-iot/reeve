import type { WorkloadInstanceListResponse } from '../../contracts/generated/workloads'
import { sortInstancesWorstFirst } from '../workloads/deployment/workloadState'

export interface PluginWorkloadHealth {
  state: string
  message: string | null
}

const SETTLED_STATES: ReadonlySet<string> = new Set(['Healthy', 'ExternallyManaged'])

export function unsettledWorkloadOf(
  pluginInstanceId: string,
  list: WorkloadInstanceListResponse | undefined,
): PluginWorkloadHealth | null {
  const aggregate = list?.pluginHealth.find((health) => health.pluginInstanceId === pluginInstanceId)?.aggregateState
  if (!aggregate || SETTLED_STATES.has(aggregate)) return null
  const worst = sortInstancesWorstFirst(
    (list?.instances ?? []).filter((item) => item.pluginInstanceId === pluginInstanceId && item.state === aggregate),
  )[0]
  return { state: aggregate, message: worst?.stateMessage ?? null }
}
