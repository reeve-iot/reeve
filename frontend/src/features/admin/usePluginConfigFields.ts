import { useMemo } from 'react'
import { useQuery } from '@tanstack/react-query'
import type { PluginConfigFieldResponse } from '../../contracts/generated/plugins'
import type { PluginManifest } from '../../contracts/pluginRepositoryContracts'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { isConfigHostToken } from './pluginConfigHosts'
import { manifestConfigSchema } from './pluginInstallShared'

export function usePluginConfigFields(
  pluginTypeId: string | null | undefined,
  manifest: PluginManifest | null,
  hostTokens: readonly string[],
): PluginConfigFieldResponse[] {
  const needsLabels = Boolean(pluginTypeId) && hostTokens.some(isConfigHostToken)
  const typesQuery = useQuery({
    queryKey: queryKeys.pluginTypes,
    queryFn: ({ signal }) => apiClient.plugins.getTypes(signal),
    enabled: needsLabels,
    retry: false,
  })
  const installed = typesQuery.data?.find((t) => t.pluginTypeId === pluginTypeId)?.configurationSchema
  return useMemo(() => {
    const fromManifest = manifestConfigSchema(manifest)
    const names = new Set(fromManifest.map((f) => f.name.toLowerCase()))
    return [...fromManifest, ...(installed ?? []).filter((f) => !names.has(f.name.toLowerCase()))]
  }, [manifest, installed])
}
