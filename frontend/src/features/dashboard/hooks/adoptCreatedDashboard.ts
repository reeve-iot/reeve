import type { QueryClient } from '@tanstack/react-query'
import type { UserDashboardResponse, UserTabEntryResponse } from '../../../contracts/generated/dashboards'
import { queryKeys } from '../../../lib/queryKeys'

export function adoptCreatedDashboard(queryClient: QueryClient, created: UserDashboardResponse) {
  queryClient.setQueryData<UserDashboardResponse[]>(queryKeys.dashboards.personal, (held) =>
    held && [...held.filter((dashboard) => dashboard.id !== created.id), created])
  queryClient.setQueryData<UserTabEntryResponse[]>(queryKeys.dashboards.tabs, (held) =>
    held && [...held.filter((tab) => tab.dashboardId !== created.id), { dashboardId: created.id, dashboardType: 'personal', sortOrder: created.sortOrder }])
}
