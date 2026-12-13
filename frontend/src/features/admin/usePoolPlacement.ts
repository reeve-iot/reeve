import { useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import type { PluginPoolResponse } from '../../contracts/generated/plugins'
import type { PluginManifest } from '../../contracts/pluginRepositoryContracts'
import { POOLS_UNREADABLE_TEXT, READING_POOLS_TITLE } from './NoPluginPoolNotice'
import { usePluginPoolList } from './usePluginPoolList'

export const CHOOSE_POOL_TITLE = 'Choose the pool this plugin type runs in.'

export interface PoolPlacement {
  applies: boolean
  typesPending: boolean
  unplaced: boolean
  needsChoice: boolean
  pools: PluginPoolResponse[]
  placedPoolId: string | null
  selectedPoolId: string
  choose: (poolId: string) => void
  poolId: string | undefined
  blocked: boolean
  blockedTitle: string | undefined
}

export function isNativeManifest(manifest: PluginManifest | null): boolean {
  return manifest !== null && manifest.loader !== 'wasm'
}

export function usePoolPlacement(manifest: PluginManifest | null, open: boolean, installed: boolean): PoolPlacement {
  const applies = isNativeManifest(manifest)
  const active = applies && open
  const [chosen, setChosen] = useState<string | null>(null)
  if (!open && chosen !== null) setChosen(null)

  const poolList = usePluginPoolList(active)
  const typesQuery = useQuery({
    queryKey: queryKeys.pluginTypes,
    queryFn: ({ signal }) => apiClient.plugins.getTypes(signal),
    enabled: active,
    retry: false,
  })

  const typeId = manifest?.pluginTypeId
  const knownType = typesQuery.data?.find((t) => t.pluginTypeId === typeId)
  const placedPoolId = knownType?.poolId ?? null
  const defaultPoolId = poolList.pools.find((p) => p.isDefault)?.id ?? ''
  const chosenStillExists = chosen !== null && poolList.pools.some((p) => p.id === chosen)
  const selectedPoolId = chosenStillExists ? chosen : defaultPoolId
  const typesPending = active && typesQuery.isLoading
  const unplaced = active && !typesPending && knownType !== undefined && knownType.runsInPool && placedPoolId === null
  const needsChoice = active && placedPoolId === null && (installed ? unplaced : true)
  const poolsPending = needsChoice && !poolList.loaded && !poolList.failed
  const blocked =
    active && (typesPending || (needsChoice && (poolList.failed || poolsPending || selectedPoolId === '')))
  const blockedTitle = !blocked
    ? undefined
    : typesPending || poolsPending
      ? READING_POOLS_TITLE
      : poolList.failed
        ? POOLS_UNREADABLE_TEXT
        : CHOOSE_POOL_TITLE

  return {
    applies: active,
    typesPending,
    unplaced,
    needsChoice,
    pools: poolList.pools,
    placedPoolId,
    selectedPoolId,
    choose: setChosen,
    poolId: needsChoice && selectedPoolId !== '' ? selectedPoolId : undefined,
    blocked,
    blockedTitle,
  }
}
