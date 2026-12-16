import { useEffect } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { subscribeToAdminHub } from '../../lib/adminHub'
import { queryKeys } from '../../lib/queryKeys'
import { workloadQueryKeys } from '../workloads/queryKeys'

export function manifestJsonOf(deploymentJson: string | null | undefined): string | null {
  return deploymentJson ? `{"deployment":${deploymentJson}}` : null
}

export function useApplicationQueries(enabled = true) {
  const typesQuery = useQuery({
    queryKey: queryKeys.applications.types,
    queryFn: ({ signal }) => apiClient.applications.types(signal),
    staleTime: 300_000,
    enabled,
  })
  const listQuery = useQuery({
    queryKey: queryKeys.applications.list,
    queryFn: ({ signal }) => apiClient.applications.list(signal),
    enabled,
    refetchInterval: (query) =>
      query.state.data?.some((application) => application.updateIntentId !== null) ? 3000 : false,
  })
  return { typesQuery, listQuery }
}

export function useRefreshLaggingType(typeLags: boolean): void {
  const queryClient = useQueryClient()
  useEffect(() => {
    if (typeLags) void queryClient.invalidateQueries({ queryKey: queryKeys.applications.types })
  }, [typeLags, queryClient])
}

export function useApplicationsRealtimeSync(): void {
  const queryClient = useQueryClient()

  useEffect(() => {
    const invalidate = () => {
      void queryClient.invalidateQueries({ queryKey: queryKeys.applications.list })
      void queryClient.invalidateQueries({ queryKey: workloadQueryKeys.all })
    }

    return subscribeToAdminHub(['WorkloadStatusChanged'], invalidate, invalidate)
  }, [queryClient])
}

export function useSingletonApplication(typeId: string, enabled = true) {
  const { typesQuery, listQuery } = useApplicationQueries(enabled)
  const type = typesQuery.data?.find((candidate) => candidate.typeId === typeId) ?? null
  const application = listQuery.data?.find((candidate) => candidate.typeId === typeId) ?? null
  useRefreshLaggingType(!!type && !!application?.availableVersion && type.version !== application.availableVersion)
  return {
    type,
    application,
    isLoading: typesQuery.isLoading || listQuery.isLoading,
    error: typesQuery.error ?? listQuery.error ?? null,
  }
}
