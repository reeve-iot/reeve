import { useQuery } from '@tanstack/react-query'
import type { PluginOperation } from '../../contracts/generated/plugins'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'

export const PLUGIN_OPERATION_RUNNING_TITLE = 'An install, update or removal of this plugin is running.'

export function isPluginOperationOpen(operation: PluginOperation | undefined): boolean {
  return operation?.finishedUtc === null
}

export function usePluginOperations(enabled: boolean): (pluginTypeId: string | null) => PluginOperation | undefined {
  const { data } = useQuery({
    queryKey: queryKeys.pluginOperations,
    queryFn: ({ signal }) => apiClient.plugins.getOperations(signal),
    enabled,
    staleTime: 0,
  })

  return (pluginTypeId) => data?.find((operation) => operation.pluginTypeId === pluginTypeId)
}
