import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { useAuthStore } from '../auth/authStore'

export function usePluginInstances() {
  const canRead = useAuthStore((state) => state.user?.permissions.includes('integrations.manage') ?? false)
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
