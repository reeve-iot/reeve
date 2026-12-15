import { useEffect } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { apiClient } from '../../../lib/api'
import { subscribeToAdminHub } from '../../../lib/adminHub'
import { queryKeys } from '../../../lib/queryKeys'
import { workloadQueryKeys } from '../../workloads/queryKeys'

export const MATTER_BRIDGE_APPLICATION_TYPE = 'matter-bridge'
export const MATTER_BRIDGE_WORKLOAD_ID = 'matter-bridge'

export function manifestJsonOf(deploymentJson: string | null | undefined): string | null {
  return deploymentJson ? `{"deployment":${deploymentJson}}` : null
}

export function useMatterBridgeApplication(enabled = true) {
  const queryClient = useQueryClient()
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
  const type = typesQuery.data?.find((candidate) => candidate.typeId === MATTER_BRIDGE_APPLICATION_TYPE) ?? null
  const application =
    listQuery.data?.find((candidate) => candidate.typeId === MATTER_BRIDGE_APPLICATION_TYPE) ?? null
  const typeLags = !!type && !!application?.availableVersion && type.version !== application.availableVersion
  useEffect(() => {
    if (typeLags) void queryClient.invalidateQueries({ queryKey: queryKeys.applications.types })
  }, [typeLags, queryClient])
  return {
    type,
    application,
    isLoading: typesQuery.isLoading || listQuery.isLoading,
    error: typesQuery.error ?? listQuery.error ?? null,
  }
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
