import { useMutation, useQueryClient } from '@tanstack/react-query'
import { apiClient } from '../../../lib/api'
import { queryKeys } from '../../../lib/queryKeys'
import { useDashboardStore } from '../store/dashboardStore'
import type { DashboardDefinition } from '../types'
import type { UserDashboardResponse, SharedDashboardResponse } from '../../../contracts/generated/dashboards'

export type DashboardType = 'personal' | 'shared'

function mergeSaved<T extends { missingReferences?: NonNullable<UserDashboardResponse['missingReferences']> }>(cached: T, saved: T): T {
  return { ...cached, ...saved, missingReferences: saved.missingReferences ?? cached.missingReferences }
}

export function useSaveDashboard(dashboardId: string, type: DashboardType) {
  const queryClient = useQueryClient()
  const markSaved = useDashboardStore((state) => state.markSaved)

  const mutation = useMutation({
    mutationFn: async (definition: DashboardDefinition) => {
      const definitionJson = JSON.stringify(definition)

      if (type === 'personal') {
        const personal = queryClient.getQueryData<UserDashboardResponse[]>(queryKeys.dashboards.personal)
        const current = personal?.find(d => d.id === dashboardId)

        return apiClient.dashboards.updatePersonal(dashboardId, {
          name: current?.name ?? 'My Dashboard',
          definitionJson,
          sortOrder: current?.sortOrder ?? 0
        })
      } else {
        const shared = queryClient.getQueryData<SharedDashboardResponse[]>(queryKeys.dashboards.shared)
        const current = shared?.find(d => d.id === dashboardId)

        return apiClient.dashboards.updateShared(dashboardId, {
          name: current?.name ?? 'Shared Dashboard',
          definitionJson
        })
      }
    },
    onSuccess: (saved) => {
      markSaved()
      if (type === 'personal') {
        const persisted = saved as UserDashboardResponse
        queryClient.setQueryData<UserDashboardResponse[]>(queryKeys.dashboards.personal, (prev) =>
          prev ? prev.map((d) => (d.id === dashboardId ? mergeSaved(d, persisted) : d)) : prev,
        )
        void queryClient.invalidateQueries({ queryKey: queryKeys.dashboards.personal, refetchType: 'none' })
      } else {
        const persisted = saved as SharedDashboardResponse
        queryClient.setQueryData<SharedDashboardResponse[]>(queryKeys.dashboards.shared, (prev) =>
          prev ? prev.map((d) => (d.id === dashboardId ? mergeSaved(d, persisted) : d)) : prev,
        )
        void queryClient.invalidateQueries({ queryKey: queryKeys.dashboards.shared, refetchType: 'none' })
      }
    },
  })

  return {
    save: mutation.mutateAsync,
    isSaving: mutation.isPending,
  }
}
