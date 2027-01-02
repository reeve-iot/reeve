import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { useHasAnyPermission } from '../../auth/authStore'

export const personalDashboardsQuery = {
  queryKey: queryKeys.dashboards.personal,
  queryFn: () => apiClient.dashboards.getPersonal(),
}

export function usePersonalDashboards() {
  return useQuery(personalDashboardsQuery)
}

export function useCanViewSharedDashboards() {
  return useHasAnyPermission('dashboards.view')
}

export function useSharedDashboards() {
  const canView = useCanViewSharedDashboards()
  return useQuery({
    queryKey: queryKeys.dashboards.shared,
    queryFn: () => apiClient.dashboards.getShared(),
    enabled: canView,
  })
}

export function useTabConfig() {
  return useQuery({
    queryKey: queryKeys.dashboards.tabs,
    queryFn: () => apiClient.dashboards.getTabs(),
  })
}
