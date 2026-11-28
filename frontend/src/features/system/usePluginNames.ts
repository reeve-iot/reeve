import { useQuery } from '@tanstack/react-query'
import type { SystemStatusBox } from '../../contracts/systemStatusContracts'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { useAuthStore } from '../auth/authStore'

export function usePluginInstances() {
  const canRead = useAuthStore((state) => state.user?.permissions.includes('integrations.manage') ?? false)
  const query = useQuery({
    queryKey: queryKeys.pluginInstances,
    queryFn: ({ signal }) => apiClient.plugins.getInstances(signal),
    retry: false,
    enabled: canRead,
  })
  const data = query.data
  return {
    nameOf: (instanceId: string) => data?.find((instance) => instance.id === instanceId)?.displayName ?? `Instance ${instanceId.slice(0, 8)}`,
    updatesAvailable: data === undefined ? null : new Set(data.filter((instance) => instance.updateAvailable).map((instance) => instance.pluginTypeId)).size,
    failed: query.isError,
  }
}

export function usePluginsBoxFact(): (box: SystemStatusBox) => SystemStatusBox {
  const { updatesAvailable, failed } = usePluginInstances()
  return (box) => {
    if (box.id !== 'plugins') return box
    if (failed) return { ...box, fact: `${box.fact} · update count unavailable` }
    if (!updatesAvailable) return box
    return { ...box, fact: `${box.fact} · ${updatesAvailable} ${updatesAvailable === 1 ? 'update' : 'updates'} available` }
  }
}
