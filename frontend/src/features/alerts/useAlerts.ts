import { useEffect, useMemo } from 'react'
import { hashKey, keepPreviousData, useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query'
import type { AlertListFilter, AlertSubjectType } from '../../contracts/alertContracts'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { subscribeToAdminHub, type AdminHubConnect } from '../../lib/adminHub'
import { useAuthStore } from '../auth/authStore'

type SharedRefresh = { readers: number; release: () => void }
const hubRefreshByClient = new WeakMap<QueryClient, Map<string, SharedRefresh>>()

function shareHubRefresh(queryClient: QueryClient, queryKey: readonly unknown[]): () => void {
  const hubRefreshByKey = hubRefreshByClient.get(queryClient) ?? new Map<string, SharedRefresh>()
  hubRefreshByClient.set(queryClient, hubRefreshByKey)
  const id = hashKey(queryKey)
  const shared = hubRefreshByKey.get(id)
  if (shared) {
    shared.readers += 1
  } else {
    const subscribedAt = Date.now()
    const refresh = () => { void queryClient.invalidateQueries({ queryKey }) }
    const onConnected = ({ firstStart }: AdminHubConnect) => {
      if (firstStart && (queryClient.getQueryState(queryKey)?.dataUpdatedAt ?? 0) >= subscribedAt) return
      void queryClient.invalidateQueries({ queryKey }, { cancelRefetch: false })
    }
    hubRefreshByKey.set(id, { readers: 1, release: subscribeToAdminHub(['AlertsChanged'], refresh, onConnected) })
  }
  return () => {
    const entry = hubRefreshByKey.get(id)
    if (!entry) return
    entry.readers -= 1
    if (entry.readers > 0) return
    hubRefreshByKey.delete(id)
    entry.release()
  }
}

export function useAlerts(filter: AlertListFilter = {}, options: { enabled?: boolean; keepPrevious?: boolean } = {}) {
  const user = useAuthStore((state) => state.user)
  const queryClient = useQueryClient()
  const filterKey = JSON.stringify(filter)
  const stableFilter = useMemo(() => JSON.parse(filterKey) as AlertListFilter, [filterKey])
  const queryKey = useMemo(() => queryKeys.alerts(stableFilter), [stableFilter])
  const enabled = !!user && (options.enabled ?? true)
  const query = useQuery({ queryKey, queryFn: ({ signal }) => apiClient.alerts.list(stableFilter, signal), enabled,
    placeholderData: options.keepPrevious ? keepPreviousData : undefined,
  })
  useEffect(() => {
    if (!enabled) return undefined
    return shareHubRefresh(queryClient, queryKey)
  }, [queryClient, queryKey, enabled])
  return query
}

export function useSubjectAlerts(subjectType: AlertSubjectType, subjectId: string, options: { enabled?: boolean } = {}) {
  return useAlerts({ subjectType, subjectId }, { enabled: !!subjectId && (options.enabled ?? true) })
}
