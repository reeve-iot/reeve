import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { useCanViewIntegrations } from '../auth/authStore'

export function usePluginInstances() {
  const canRead = useCanViewIntegrations()
  const { data } = useQuery({
    queryKey: queryKeys.pluginInstances,
    queryFn: ({ signal }) => apiClient.plugins.getInstances(signal),
    retry: false,
    enabled: canRead,
  })
  return {
    nameOf: (instanceId: string) => data?.find((instance) => instance.id === instanceId)?.displayName ?? `Instance ${instanceId.slice(0, 8)}`,
  }
}
