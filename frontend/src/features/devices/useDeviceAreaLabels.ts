import { useQueries, useQuery } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import type { AreaLabels } from '../../lib/fallbackNames'
import { queryKeys } from '../../lib/queryKeys'

const NO_LABELS: AreaLabels = {}

export function useDeviceAreaLabels(logicalDeviceId: string | null): AreaLabels {
  const query = useQuery({
    queryKey: queryKeys.deviceAreaLabels(logicalDeviceId ?? ''),
    queryFn: ({ signal }) => apiClient.devices.getAreaLabels(logicalDeviceId ?? '', signal),
    select: (response) => response.labels,
    enabled: logicalDeviceId !== null,
  })
  return query.data ?? NO_LABELS
}

export function useDevicesAreaLabels(logicalDeviceIds: readonly string[]): Readonly<Record<string, AreaLabels>> {
  return useQueries({
    queries: logicalDeviceIds.map((id) => ({
      queryKey: queryKeys.deviceAreaLabels(id),
      queryFn: ({ signal }: { signal: AbortSignal }) => apiClient.devices.getAreaLabels(id, signal),
    })),
    combine: (results) => Object.fromEntries(logicalDeviceIds.map((id, index) => [id, results[index]?.data?.labels ?? NO_LABELS])),
  })
}
