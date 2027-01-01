import { notifyManager, replaceEqualDeep, type Query, type QueryObserverResult } from '@tanstack/react-query'
import { hasPermission, useAuthStore } from '../../auth/authStore'
import type { Snapshot } from '../contract/sdk'

export interface Reading<V> {
  snapshot: (stale: boolean) => Snapshot<V>
  observes: (query: Query) => boolean
  reopen: (query: Query) => void
  permissionsChanged?: () => void
  close: () => void
}

interface ObserverLike<T> {
  subscribe: (listener: () => void) => () => void
  getCurrentResult: () => QueryObserverResult<T>
  getCurrentQuery: () => object
}

export function observe<T>(create: () => ObserverLike<T>, changed: () => void) {
  const subscribe = (observer: ObserverLike<T>) => {
    let open = true
    const unsubscribe = observer.subscribe(
      notifyManager.batchCalls(() => {
        if (open) changed()
      }),
    )
    return () => {
      open = false
      unsubscribe()
    }
  }
  let observer = create()
  let unsubscribe = subscribe(observer)
  return {
    result: () => observer.getCurrentResult(),
    observes: (query: Query) => observer.getCurrentQuery() === query,
    reopen: () => {
      unsubscribe()
      observer = create()
      unsubscribe = subscribe(observer)
      changed()
    },
    close: () => unsubscribe(),
  }
}

export function mayAny(...codes: string[]): boolean {
  const permissions = useAuthStore.getState().user?.permissions ?? []
  return codes.some((code) => hasPermission(code, permissions))
}

export function keepById<T extends { id: string }>(previous: T[], next: T[]): T[] {
  const known = new Map(previous.map((item) => [item.id, item]))
  const kept = next.map((item) => {
    const before = known.get(item.id)
    return before ? replaceEqualDeep(before, item) : item
  })
  const same = kept.length === previous.length && kept.every((item, index) => item === previous[index])
  return same ? previous : kept
}

export function keptSnapshot<T, V>(result: QueryObserverResult<T>, view: (data: T) => V): Snapshot<V> {
  if (result.data !== undefined) return { status: 'ready', value: view(result.data), stale: false }
  return result.error ? { status: 'failed', message: result.error.message } : { status: 'loading' }
}
