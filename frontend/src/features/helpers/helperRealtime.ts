import { replaceEqualDeep, type QueryClient } from '@tanstack/react-query'
import { helperValueChangedEventSchema } from '../../contracts/generated/automations'
import { helperEvaluationStatusSchema, type Helper } from '../../contracts/helperContracts'
import { queryKeys } from '../../lib/queryKeys'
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

export function receiveHelperValue(queryClient: QueryClient, payload: unknown): void {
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

export function forgetHelperValues(): void {
  latestHelperChanges.clear()
}

export function refreshHelpersReadBefore(queryClient: QueryClient, moment: number): void {
  void queryClient.invalidateQueries({
    queryKey: queryKeys.helpersAll,
    predicate: (query) => query.state.dataUpdatedAt < moment,
  })
}
