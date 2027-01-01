import type { QueryClient } from '@tanstack/react-query'
import type { Helper } from '../../../contracts/helperContracts'
import { currentSessionGeneration, isSessionGenerationStale } from '../../../lib/queryClient'
import { queryKeys } from '../../../lib/queryKeys'

interface CachedHelper {
  read: () => string | undefined
  write: (valueJson: string) => void
}

function cachedHelpers(client: QueryClient, id: string): CachedHelper[] {
  const listKey = queryKeys.helpers(null)
  const detailKey = queryKeys.helper(id)
  return [
    {
      read: () => client.getQueryData<Helper[]>(listKey)?.find((helper) => helper.id === id)?.valueJson,
      write: (valueJson) => {
        client.setQueryData<Helper[]>(listKey, (list) =>
          list?.map((helper) => (helper.id === id ? { ...helper, valueJson } : helper)),
        )
      },
    },
    {
      read: () => client.getQueryData<Helper>(detailKey)?.valueJson,
      write: (valueJson) => {
        client.setQueryData<Helper>(detailKey, (helper) => helper && { ...helper, valueJson })
      },
    },
  ]
}

function writeOptimistically(entry: CachedHelper, next: (valueJson: string) => string): () => void {
  const previous = entry.read()
  if (previous === undefined) return () => {}
  const optimistic = next(previous)
  entry.write(optimistic)
  return () => {
    if (entry.read() === optimistic) entry.write(previous)
  }
}

export async function writeHelper(
  client: QueryClient,
  helperId: string,
  next: (valueJson: string) => string,
  send: () => Promise<unknown>,
): Promise<void> {
  const generation = currentSessionGeneration()
  await client.cancelQueries({ queryKey: queryKeys.helpersAll })
  const rollbacks = isSessionGenerationStale(generation)
    ? []
    : cachedHelpers(client, helperId).map((entry) => writeOptimistically(entry, next))
  try {
    await send()
  } catch (error) {
    if (!isSessionGenerationStale(generation)) rollbacks.forEach((rollback) => rollback())
    throw error
  } finally {
    if (!isSessionGenerationStale(generation)) void client.invalidateQueries({ queryKey: queryKeys.helpersAll })
  }
}
