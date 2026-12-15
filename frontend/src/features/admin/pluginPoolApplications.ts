import { useMemo } from 'react'
import { useApplicationQueries, useRefreshLaggingType } from '../applications/applicationQueries'

export const PLUGIN_POOL_APPLICATION_TYPE = 'plugin-pool'
export const PLUGIN_POOL_WORKLOAD_ID = 'plugin-pool'

export function usePluginPoolApplications(enabled: boolean) {
  const { typesQuery, listQuery } = useApplicationQueries(enabled)
  const type = typesQuery.data?.find((candidate) => candidate.typeId === PLUGIN_POOL_APPLICATION_TYPE) ?? null
  const applications = useMemo(
    () => (listQuery.data ?? []).filter((candidate) => candidate.typeId === PLUGIN_POOL_APPLICATION_TYPE),
    [listQuery.data],
  )
  useRefreshLaggingType(
    !!type && applications.some((candidate) => !!candidate.availableVersion && candidate.availableVersion !== type.version),
  )
  return { type, applications, loaded: listQuery.isSuccess, error: typesQuery.error ?? listQuery.error ?? null }
}
