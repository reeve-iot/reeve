import { useMemo } from 'react'
import { keepPreviousData, useQuery } from '@tanstack/react-query'
import type { AlertListFilter, AlertSubjectType } from '../../contracts/alertContracts'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { useAuthStore } from '../auth/authStore'

export function useAlerts(filter: AlertListFilter = {}, options: { enabled?: boolean; keepPrevious?: boolean } = {}) {
  const user = useAuthStore((state) => state.user)
  const filterKey = JSON.stringify(filter)
  const stableFilter = useMemo(() => JSON.parse(filterKey) as AlertListFilter, [filterKey])
  const queryKey = useMemo(() => queryKeys.alerts(stableFilter), [stableFilter])
  const enabled = !!user && (options.enabled ?? true)
  return useQuery({ queryKey, queryFn: ({ signal }) => apiClient.alerts.list(stableFilter, signal), enabled,
    placeholderData: options.keepPrevious ? keepPreviousData : undefined,
  })
}

export function useSubjectAlerts(subjectType: AlertSubjectType, subjectId: string, options: { enabled?: boolean } = {}) {
  return useAlerts({ subjectType, subjectId }, { enabled: !!subjectId && (options.enabled ?? true) })
}
