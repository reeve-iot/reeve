import type { HubConnection } from '@microsoft/signalr'
import type { Query, QueryClient } from '@tanstack/react-query'
import { changedMessageSchema, type ChangeKind } from '../../contracts/generated/ops'
import { apiClient } from '../../lib/api'
import { marksOf, type ChangeMark } from '../../lib/changedBy'
import { queryKeys } from '../../lib/queryKeys'
import { useAuthStore } from '../auth/authStore'

const COLLECT_MS = 100
const READ_AGAIN_SPREAD_MS = 5_000

type Collected = Map<ChangeKind, Set<string> | 'all'>

function collect(collected: Collected, kind: ChangeKind, ids: readonly string[] | null | undefined) {
  const held = collected.get(kind)
  if (held === 'all') return
  collected.set(kind, ids ? new Set([...(held ?? []), ...ids]) : 'all')
}

function touches(collected: Collected, mark: ChangeMark): boolean {
  if (typeof mark === 'string') return collected.has(mark)
  const held = collected.get(mark.kind)
  return held === 'all' || (held?.has(mark.id) ?? false)
}

function concerns(collected: Collected, kind: ChangeKind, userId: string | undefined): boolean {
  return userId !== undefined && touches(collected, { kind, id: userId })
}

export interface ChangeFollower {
  readEverythingAgain(): Promise<void>
  dispose(): void
}

export function followChanges(connection: HubConnection, queryClient: QueryClient): ChangeFollower {
  let disposed = false
  let collected: Collected = new Map()
  let collecting: ReturnType<typeof setTimeout> | null = null
  let spreading: ReturnType<typeof setTimeout> | null = null
  let waiting: Array<() => void> = []
  const readOnceMore = new WeakSet<Query>()

  const invalidate = (predicate: (query: Query) => boolean): Promise<void> => {
    for (const query of queryClient.getQueryCache().findAll({ predicate })) {
      if (query.state.fetchStatus !== 'fetching' || query.state.data !== undefined || readOnceMore.has(query)) continue
      readOnceMore.add(query)
      const again = () => {
        readOnceMore.delete(query)
        if (!disposed) void invalidate((candidate) => candidate === query)
      }
      void query.promise?.then(again, again)
    }
    return queryClient.invalidateQueries({ predicate })
  }

  const readMe = async () => {
    const me = await queryClient
      .fetchQuery({ queryKey: queryKeys.auth.me, queryFn: ({ signal }) => apiClient.auth.me(signal), staleTime: 0 })
      .catch(() => null)
    if (me && !disposed) useAuthStore.getState().setAuthenticated(me)
  }

  const readEverything = () => Promise.all([readMe(), invalidate(() => true)]).then(() => undefined)

  const apply = () => {
    collecting = null
    const changes = collected
    collected = new Map()
    const userId = useAuthStore.getState().user?.id
    if (concerns(changes, 'Access', userId)) {
      void readEverything()
      return
    }
    if (concerns(changes, 'User', userId)) void readMe()
    void invalidate((query) => marksOf(query.queryKey).some((mark) => touches(changes, mark)))
  }

  const readEverythingAgain = () =>
    new Promise<void>((resolve) => {
      waiting.push(resolve)
      spreading ??= setTimeout(() => {
        spreading = null
        const resolvers = waiting
        waiting = []
        void readEverything().then(() => resolvers.forEach((done) => done()))
      }, Math.random() * READ_AGAIN_SPREAD_MS)
    })

  connection.on('changed', (payload: unknown) => {
    const parsed = changedMessageSchema.safeParse(payload)
    if (!parsed.success) return
    collect(collected, parsed.data.kind, parsed.data.ids)
    collecting ??= setTimeout(apply, COLLECT_MS)
  })
  connection.on('changesMissed', () => { void readEverythingAgain() })

  return {
    readEverythingAgain,
    dispose() {
      disposed = true
      if (collecting !== null) clearTimeout(collecting)
      if (spreading !== null) clearTimeout(spreading)
    },
  }
}
