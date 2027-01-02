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
  const readOnceMore = new WeakMap<Query, Promise<void>>()

  const readAfter = (query: Query): Promise<void> => {
    const held = readOnceMore.get(query)
    if (held) return held
    const again = () => {
      readOnceMore.delete(query)
      return disposed ? undefined : invalidate((candidate) => candidate === query)
    }
    const next = Promise.resolve(query.promise).then(again, again)
    readOnceMore.set(query, next)
    return next
  }

  const invalidate = (predicate: (query: Query) => boolean): Promise<void> => {
    const running = queryClient.getQueryCache().findAll({ predicate, fetchStatus: 'fetching' }).map(readAfter)
    return Promise.all([queryClient.invalidateQueries({ predicate }, { cancelRefetch: false }), ...running]).then(() => undefined)
  }

  const readMe = async () => {
    const me = await queryClient
      .query({ queryKey: queryKeys.auth.me, queryFn: ({ signal }) => apiClient.auth.me(signal), staleTime: 0 })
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

  const readForWaiting = () => {
    spreading = null
    const resolvers = waiting
    waiting = []
    void readEverything().then(() => resolvers.forEach((done) => done()))
  }

  const readEverythingAgain = () =>
    new Promise<void>((resolve) => {
      waiting.push(resolve)
      spreading ??= setTimeout(readForWaiting, Math.random() * READ_AGAIN_SPREAD_MS)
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
