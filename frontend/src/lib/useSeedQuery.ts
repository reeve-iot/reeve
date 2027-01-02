import { useState } from 'react'
import { hashKey, useQuery, useQueryClient, type QueryClient, type QueryKey, type UseQueryOptions } from '@tanstack/react-query'

export type SeedQueryResult<TData> = ReturnType<typeof useSeedQuery<TData, QueryKey>>

export function useSeedQuery<TData, TKey extends QueryKey>(options: UseQueryOptions<TData, Error, TData, TKey>) {
  const client = useQueryClient()
  const query = useQuery(options)
  const opened = options.enabled === false ? null : hashKey(options.queryKey)
  const [seeded, setSeeded] = useState<string | null>(null)
  const current = opened !== null && query.data !== undefined && client.getQueryState(options.queryKey)?.isInvalidated !== true
  const ready = current || (opened !== null && seeded === opened)
  const failed = !ready && query.isError && !query.isFetching
  if (current && seeded !== opened) setSeeded(opened)
  if (opened === null && seeded !== null) setSeeded(null)

  return {
    data: ready ? query.data : undefined,
    isLoading: opened !== null && !ready && !failed,
    isPending: !ready && !failed,
    isSuccess: ready,
    isError: failed,
    isFetching: query.isFetching,
    error: query.error,
    refetch: query.refetch,
  }
}

export function markForSeeding(client: QueryClient, queryKey: QueryKey) {
  void client.invalidateQueries({ queryKey, exact: true, refetchType: 'none' })
}

export function writeRow<TRow extends { id: string }>(client: QueryClient, queryKey: QueryKey, row: TRow) {
  client.setQueryData<TRow[]>(queryKey, (held) => held?.map((item) => (item.id === row.id ? row : item)))
}
