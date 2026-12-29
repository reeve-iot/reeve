import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../../lib/api'
import { formatTimestamp } from '../../../lib/formatDate'
import type { RetainedVolumeSummary } from '../../../contracts/generated/workloads'
import { workloadQueryKeys } from '../queryKeys'

export type RetainedRestoreChoices = Record<string, { volumeId: string; resourceName: string } | 'fresh'>

export function useRetainedVolumes(moduleId: string, enabled = true) {
  return useQuery({
    queryKey: workloadQueryKeys.retainedVolumes(moduleId),
    queryFn: ({ signal }) => apiClient.workloads.retainedVolumes(moduleId, signal),
    enabled: enabled && moduleId.length > 0,
  })
}

export function keptSince(volume: RetainedVolumeSummary): string {
  return `kept since ${formatTimestamp(volume.retainedAtUtc, { variant: 'precise' })}`
}

export function restoredVolumes(
  volumes: readonly RetainedVolumeSummary[],
  choices: RetainedRestoreChoices,
): RetainedVolumeSummary[] {
  return volumes.filter((volume) => {
    const choice = choices[volume.id]
    return choice !== undefined && choice !== 'fresh'
  })
}

export function restoreParameters(choices: RetainedRestoreChoices): Record<string, string> {
  const parameters: Record<string, string> = {}
  for (const choice of Object.values(choices)) {
    if (choice !== 'fresh') parameters[`existingClaim.${choice.volumeId}`] = choice.resourceName
  }
  return parameters
}

export function offeredChoices(
  volumes: readonly RetainedVolumeSummary[],
  choices: RetainedRestoreChoices,
): RetainedRestoreChoices {
  const offered = new Set(volumes.map((volume) => volume.id))
  return Object.fromEntries(Object.entries(choices).filter(([id]) => offered.has(id)))
}

export function undecidedVolumes(
  volumes: readonly RetainedVolumeSummary[],
  choices: RetainedRestoreChoices,
): RetainedVolumeSummary[] {
  const restored = new Set(restoredVolumes(volumes, choices).map((volume) => volume.volumeId))
  return volumes.filter((volume) => choices[volume.id] === undefined && !restored.has(volume.volumeId))
}
