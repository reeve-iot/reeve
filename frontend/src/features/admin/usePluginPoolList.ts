import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { NO_PLUGIN_POOL_TEXT, POOLS_UNREADABLE_TEXT, READING_POOLS_TITLE } from './NoPluginPoolNotice'
import type { PluginPoolResponse } from '../../contracts/generated/plugins'

export interface PluginPoolList {
  pools: PluginPoolResponse[]
  loaded: boolean
  failed: boolean
  noPool: boolean
  installBlocked: boolean
  installBlockedReason: string | undefined
}

export function usePluginPoolList(enabled: boolean): PluginPoolList {
  const query = useQuery({
    queryKey: queryKeys.pluginPools,
    queryFn: ({ signal }) => apiClient.pluginPools.list(signal),
    enabled,
    retry: false,
  })
  const pools = query.data ?? []
  const loaded = query.data !== undefined
  const failed = enabled && query.isError
  const noPool = enabled && loaded && pools.length === 0
  const installBlocked = enabled && !(loaded && pools.length > 0)
  return {
    pools,
    loaded,
    failed,
    noPool,
    installBlocked,
    installBlockedReason: !installBlocked ? undefined : failed ? POOLS_UNREADABLE_TEXT : noPool ? NO_PLUGIN_POOL_TEXT : READING_POOLS_TITLE,
  }
}
