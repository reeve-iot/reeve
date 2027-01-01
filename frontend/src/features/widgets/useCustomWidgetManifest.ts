import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { widgetManifestSchema, type WidgetManifest } from '../dashboard/widgets/custom/widgetManifestSchema'
import type { CustomWidget } from '../dashboard/types'

export type CustomWidgetSource = Pick<CustomWidget, 'installationId' | 'repositoryId' | 'catalogWidgetId'>

export function hasWidgetSource(widget: CustomWidgetSource): boolean {
  return Boolean(widget.installationId && widget.repositoryId && widget.catalogWidgetId)
}

function parseManifest(data: unknown): WidgetManifest {
  const result = widgetManifestSchema.safeParse(data)
  if (!result.success) throw new Error('Invalid widget manifest')
  return result.data
}

export function customWidgetRuntimeUrl(widget: CustomWidgetSource): string {
  return `/api/widgets/installed/${widget.installationId}/runtime.html`
}

export function useCustomWidgetManifest(widget: CustomWidgetSource) {
  const hasSource = hasWidgetSource(widget)

  const installedQuery = useQuery({
    queryKey: queryKeys.widgetInstalledManifest(widget.installationId ?? ''),
    queryFn: async ({ signal }) =>
      parseManifest(await apiClient.widgets.getInstalledManifest(widget.installationId as string, signal)),
    enabled: hasSource,
  })

  return {
    manifest: installedQuery.data ?? null,
    isLoading: installedQuery.isLoading,
    error: installedQuery.data === undefined ? installedQuery.error : null,
    hasSource,
  }
}

export function useCustomWidgetSdkVerdict(widget: CustomWidgetSource, manifest: WidgetManifest | null) {
  const declaresFloor = manifest?.minSdkVersion !== undefined

  const query = useQuery({
    queryKey: queryKeys.widgetInstalledCompatibility(widget.installationId ?? ''),
    queryFn: ({ signal }) => apiClient.widgets.getInstalledCompatibility(widget.installationId as string, signal),
    enabled: declaresFloor,
  })

  return {
    verdict: declaresFloor ? (query.data?.sdkCompatibility ?? null) : null,
    isPending: declaresFloor && query.isPending,
    error: declaresFloor && query.data === undefined ? query.error : null,
  }
}
