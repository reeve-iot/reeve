import { useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import type { PluginPoolResponse, PluginReleasePython } from '../../contracts/generated/plugins'
import type { PluginManifest } from '../../contracts/pluginRepositoryContracts'
import { POOLS_UNREADABLE_TEXT, READING_POOLS_TITLE } from './NoPluginPoolNotice'
import { usePluginPoolList } from './usePluginPoolList'
import { useReleasePython, type PluginReleaseRef } from './useReleasePython'

export const CHOOSE_POOL_TITLE = 'Choose the pool this plugin type runs in.'

export interface PoolPlacement {
  applies: boolean
  pending: boolean
  unplaced: boolean
  needsChoice: boolean
  pools: PluginPoolResponse[]
  placedPoolId: string | null
  selectedPoolId: string
  choose: (poolId: string) => void
  poolId: string | undefined
  blocked: boolean
  blockedTitle: string | undefined
  python: PluginReleasePython | null
  pythonRefusal: string | null
  unfitReasonOf: (poolId: string) => string | undefined
}

function blockedTitleOf(reading: boolean, unreadable: boolean, refusal: string | null): string {
  if (reading) return READING_POOLS_TITLE
  if (unreadable) return POOLS_UNREADABLE_TEXT
  return refusal ?? CHOOSE_POOL_TITLE
}

export function usePoolPlacement(
  manifest: PluginManifest | null,
  open: boolean,
  installed: boolean,
  release: PluginReleaseRef,
): PoolPlacement {
  const applies = manifest !== null
  const active = applies && open
  const [chosen, setChosen] = useState<string | null>(null)
  if (!open && chosen !== null) setChosen(null)

  const poolList = usePluginPoolList(active)
  const { python, pending: pythonPending } = useReleasePython(release, manifest, active)
  const unfitReasonOf = (poolId: string) => python?.unfitPools.find((unfit) => unfit.poolId === poolId)?.reason
  const pythonRefusal = python?.refusal ?? null
  const typesQuery = useQuery({
    queryKey: queryKeys.pluginTypes,
    queryFn: ({ signal }) => apiClient.plugins.getTypes(signal),
    enabled: active,
    retry: false,
  })

  const typeId = manifest?.pluginTypeId
  const knownType = typesQuery.data?.find((t) => t.pluginTypeId === typeId)
  const placedPoolId = knownType?.poolId ?? null
  const defaultPoolId = poolList.pools.find((p) => p.isDefault && unfitReasonOf(p.id) === undefined)?.id ?? ''
  const chosenStillExists = chosen !== null && poolList.pools.some((p) => p.id === chosen && unfitReasonOf(p.id) === undefined)
  const selectedPoolId = chosenStillExists ? chosen : defaultPoolId
  const typesPending = active && typesQuery.isLoading
  const unplaced = active && !typesPending && knownType !== undefined && knownType.runsInPool && placedPoolId === null
  const needsChoice = active && placedPoolId === null && (installed ? unplaced : true)
  const poolsPending = needsChoice && !poolList.loaded && !poolList.failed
  const pending = typesPending || pythonPending
  const blocked =
    active && (pending || pythonRefusal !== null || (needsChoice && (poolList.failed || poolsPending || selectedPoolId === '')))
  const blockedTitle = blocked ? blockedTitleOf(pending || poolsPending, poolList.failed, pythonRefusal) : undefined

  return {
    applies: active,
    pending,
    unplaced,
    needsChoice,
    pools: poolList.pools,
    placedPoolId,
    selectedPoolId,
    choose: setChosen,
    poolId: needsChoice && selectedPoolId !== '' ? selectedPoolId : undefined,
    blocked,
    blockedTitle,
    python,
    pythonRefusal,
    unfitReasonOf,
  }
}
