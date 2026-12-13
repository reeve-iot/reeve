import type { PluginInstanceResponse } from '../../contracts/generated/plugins'

export const STARTING_REFETCH_MS = 2_000
export const STARTING_GIVE_UP_MS = 30_000

function servingReplicaReportsUnknown(instance: PluginInstanceResponse): boolean {
  const healthComesFromAnotherReplica = instance.healthReplicaId !== null && instance.healthReplicaId !== instance.replicaId
  return !healthComesFromAnotherReplica && instance.replicaHealthStatus === 'Unknown'
}

export function isStartingInstance(instance: PluginInstanceResponse): boolean {
  return instance.isEnabled && (instance.healthStatus === 'Unknown' || servingReplicaReportsUnknown(instance))
}

export function startingRefetchDelay(
  instances: readonly PluginInstanceResponse[] | undefined,
  firstSeen: Map<string, number>,
  now: number,
): number | false {
  const starting = new Set((instances ?? []).filter(isStartingInstance).map((instance) => instance.id))
  for (const id of firstSeen.keys()) {
    if (!starting.has(id)) firstSeen.delete(id)
  }
  let watching = false
  for (const id of starting) {
    const since = firstSeen.get(id) ?? now
    firstSeen.set(id, since)
    if (now - since < STARTING_GIVE_UP_MS) watching = true
  }
  return watching ? STARTING_REFETCH_MS : false
}
