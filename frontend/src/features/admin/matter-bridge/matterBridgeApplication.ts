import { useApplicationQueries, useRefreshLaggingType } from '../../applications/applicationQueries'

export { manifestJsonOf, useApplicationsRealtimeSync } from '../../applications/applicationQueries'

export const MATTER_BRIDGE_APPLICATION_TYPE = 'matter-bridge'
export const MATTER_BRIDGE_WORKLOAD_ID = 'matter-bridge'

export function useMatterBridgeApplication(enabled = true) {
  const { typesQuery, listQuery } = useApplicationQueries(enabled)
  const type = typesQuery.data?.find((candidate) => candidate.typeId === MATTER_BRIDGE_APPLICATION_TYPE) ?? null
  const application =
    listQuery.data?.find((candidate) => candidate.typeId === MATTER_BRIDGE_APPLICATION_TYPE) ?? null
  useRefreshLaggingType(!!type && !!application?.availableVersion && type.version !== application.availableVersion)
  return {
    type,
    application,
    isLoading: typesQuery.isLoading || listQuery.isLoading,
    error: typesQuery.error ?? listQuery.error ?? null,
  }
}
