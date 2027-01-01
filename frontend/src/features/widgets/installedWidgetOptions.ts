import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import type { InstalledWidgetChoice, WidgetSdkCompatibility } from '../../contracts/generated/dashboards'

export interface InstalledWidgetOption {
  installationId: string
  repositoryId: string
  repositoryName: string
  widgetId: string
  installedVersion: string
  installedYanked: boolean
  installedUtc: string
  dashboardReferenceCount: number
  displayName: string
  sdkCompatibility: WidgetSdkCompatibility | null
}

export function useInstalledWidgetOptions() {
  const installedQuery = useQuery({
    queryKey: queryKeys.widgetInstalled,
    queryFn: ({ signal }) => apiClient.widgets.getInstalled(signal),
  })

  const galleryQuery = useQuery({
    queryKey: queryKeys.widgetGallery({ pageSize: 200 }),
    queryFn: ({ signal }) => apiClient.widgets.listGallery({ pageSize: 200 }, signal),
  })

  const options: InstalledWidgetOption[] = (installedQuery.data ?? []).map((installation) => {
    const entry = galleryQuery.data?.items?.find(
      (item) => item.repositoryId === installation.repositoryId && item.widgetId === installation.widgetId,
    )
    return {
      installationId: installation.installationId,
      repositoryId: installation.repositoryId,
      repositoryName: installation.repositoryName,
      widgetId: installation.widgetId,
      installedVersion: installation.installedVersion,
      installedYanked: installation.installedYanked,
      installedUtc: String(installation.installedUtc),
      dashboardReferenceCount: installation.dashboardReferenceCount,
      displayName: entry?.name ?? installation.widgetId,
      sdkCompatibility: installation.sdkCompatibility ?? null,
    }
  })

  return {
    options,
    isLoading: installedQuery.isLoading,
    isError: installedQuery.isError,
    error: installedQuery.error,
    refetch: installedQuery.refetch,
  }
}

export function useInstalledWidgetChoices({ enabled = true } = {}): readonly InstalledWidgetChoice[] {
  const { data } = useQuery({
    enabled,
    queryKey: queryKeys.widgetInstalledChoices,
    queryFn: ({ signal }) => apiClient.widgets.getInstalledChoices(signal),
  })
  return data ?? []
}
