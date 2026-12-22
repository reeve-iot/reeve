import { useEffect, useRef } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import type { PluginOperation } from '../../contracts/generated/plugins'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'

const OPEN_REFRESH_MS = 3000

export const PLUGIN_OPERATION_RUNNING_TITLE = 'An install, update or removal of this plugin is running.'

export function isPluginOperationOpen(operation: PluginOperation | undefined): boolean {
  return operation !== undefined && operation.finishedUtc === null
}

export function usePluginOperations(enabled: boolean): (pluginTypeId: string | null) => PluginOperation | undefined {
  const queryClient = useQueryClient()
  const { data } = useQuery({
    queryKey: queryKeys.pluginOperations,
    queryFn: ({ signal }) => apiClient.plugins.getOperations(signal),
    enabled,
    staleTime: 0,
    refetchInterval: (query) => (query.state.data?.some(isPluginOperationOpen) ? OPEN_REFRESH_MS : false),
  })

  const openBefore = useRef<ReadonlySet<string>>(new Set())
  useEffect(() => {
    if (!data) return
    const open = new Set(data.filter(isPluginOperationOpen).map((operation) => operation.id))
    const anyEnded = [...openBefore.current].some((id) => !open.has(id))
    openBefore.current = open
    if (!anyEnded) return
    for (const queryKey of [queryKeys.pluginTypes, queryKeys.pluginInstances, queryKeys.pluginMarketplace, queryKeys.pluginRepositories]) {
      void queryClient.invalidateQueries({ queryKey })
    }
  }, [data, queryClient])

  return (pluginTypeId) => data?.find((operation) => operation.pluginTypeId === pluginTypeId)
}
