import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import type { PluginPoolResponse } from '../../contracts/generated/plugins'

export interface PluginPoolList {
  pools: PluginPoolResponse[]
  loaded: boolean
  noPool: boolean
}

export function usePluginPoolList(enabled: boolean): PluginPoolList {
  const query = useQuery({
    queryKey: queryKeys.pluginPools,
    queryFn: ({ signal }) => apiClient.pluginPools.list(signal),
    enabled,
    retry: false,
  })
  const pools = query.data ?? []
  return { pools, loaded: query.data !== undefined, noPool: enabled && query.data !== undefined && pools.length === 0 }
}
