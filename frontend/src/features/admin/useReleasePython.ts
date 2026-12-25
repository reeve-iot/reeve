import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import type { PluginReleasePython } from '../../contracts/generated/plugins'
import type { PluginManifest } from '../../contracts/pluginRepositoryContracts'

export interface PluginReleaseRef {
  repositoryId: string
  version: string | null
}

export function useReleasePython(
  { repositoryId, version }: PluginReleaseRef,
  manifest: PluginManifest | null,
  enabled: boolean,
): { python: PluginReleasePython | null; pending: boolean } {
  const active = enabled && version !== null && manifest?.python != null
  const query = useQuery({
    queryKey: queryKeys.pluginRepositoryReleases(repositoryId),
    queryFn: ({ signal }) => apiClient.pluginRepositories.listReleases(repositoryId, signal),
    enabled: active,
  })
  const release = active ? query.data?.find((candidate) => candidate.version === version) : undefined
  return { python: release?.python ?? null, pending: active && query.isLoading }
}
