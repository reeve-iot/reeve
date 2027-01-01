import { useEffect } from 'react'
import { replaceEqualDeep, useQueryClient, type QueryClient } from '@tanstack/react-query'
import { helperValueChangedEventSchema } from '../../contracts/generated/automations'
import { helperEvaluationStatusSchema, type Helper } from '../../contracts/helperContracts'
import { subscribeToAdminHub } from '../../lib/adminHub'
import { queryKeys } from '../../lib/queryKeys'
import { useHasAnyPermission } from '../auth/authStore'
import { latestHelperChanges } from './latestHelperChanges'

type HelperData = Helper | Helper[] | undefined

function newest(helper: Helper): Helper {
  const change = latestHelperChanges.get(helper.id)
  if (!change || change.version <= (helper.version ?? 0)) return helper
  return {
    ...helper,
    valueJson: change.valueJson,
    lastEvaluationStatus: helperEvaluationStatusSchema.catch('Unknown').parse(change.lastEvaluationStatus),
    lastEvaluationDetail: change.lastEvaluationDetail,
    lastEvaluationStatusChangedAtUtc: change.lastEvaluationStatusChangedAtUtc,
    updatedAtUtc: Date.parse(change.updatedAtUtc) > Date.parse(helper.updatedAtUtc) ? change.updatedAtUtc : helper.updatedAtUtc,
    version: change.version,
  }
}

function overlay(data: HelperData): HelperData {
  if (!data) return data
  if (!Array.isArray(data)) return newest(data)
  const next = data.map(newest)
  return next.every((helper, index) => helper === data[index]) ? data : next
}

export const helperQueryOptions = {
  structuralSharing: (previous: unknown, next: unknown) => replaceEqualDeep(previous, overlay(next as HelperData)),
}

function receive(queryClient: QueryClient, payload: unknown) {
  const parsed = helperValueChangedEventSchema.safeParse(payload)
  if (!parsed.success) return
  const change = parsed.data
  if ((latestHelperChanges.get(change.id)?.version ?? 0) >= change.version) return
  latestHelperChanges.set(change.id, change)
  for (const [queryKey, data] of queryClient.getQueriesData<HelperData>({ queryKey: queryKeys.helpersAll })) {
    const updated = overlay(data)
    if (updated !== data) queryClient.setQueryData(queryKey, updated)
  }
}

function listen(queryClient: QueryClient): () => void {
  const subscribedAt = Date.now()
  return subscribeToAdminHub(
    ['HelperValueChanged'],
    (payload) => receive(queryClient, payload),
    ({ firstStart }) => {
      latestHelperChanges.clear()
      void queryClient.invalidateQueries({
        queryKey: queryKeys.helpersAll,
        predicate: (query) => !firstStart || query.state.dataUpdatedAt < subscribedAt,
      })
    },
  )
}

type Shared = { readers: number; release: () => void }
const sharedByClient = new WeakMap<QueryClient, Shared>()

export function subscribe(queryClient: QueryClient): () => void {
  const shared = sharedByClient.get(queryClient)
  const entry = shared ?? { readers: 0, release: listen(queryClient) }
  entry.readers += 1
  sharedByClient.set(queryClient, entry)
  return () => {
    entry.readers -= 1
    if (entry.readers > 0) return
    sharedByClient.delete(queryClient)
    latestHelperChanges.clear()
    entry.release()
  }
}

export function useHelperRealtime(): void {
  const queryClient = useQueryClient()
  const mayRead = useHasAnyPermission('helpers.manage', 'dashboards.view')

  useEffect(() => {
    if (!mayRead) return undefined
    return subscribe(queryClient)
  }, [mayRead, queryClient])
}
