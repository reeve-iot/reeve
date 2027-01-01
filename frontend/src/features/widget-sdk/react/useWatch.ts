import { useMemo, useSyncExternalStore } from 'react'
import { useAuthStore } from '../../auth/authStore'
import type { HostViews } from '../contract/refs'
import type { Snapshot, Stop } from '../contract/sdk'
import type { ServedKind, ServedRefs } from '../host/readers'
import type { ServedHost } from '../host/widgetHost'
import { useReportRemovedTargets, type RemovedTarget } from './removedTargetReport'
import { useWidgetHost } from './WidgetHostContext'

const LOADING = { status: 'loading' } as const

function createStore<K extends ServedKind>(host: ServedHost, ref: (ServedRefs[K] & { kind: K }) | null) {
  let snapshot: Snapshot<HostViews[K]> = LOADING
  return {
    subscribe: (changed: () => void): Stop => {
      if (ref === null) return () => {}
      return host.watch<K>(ref, (next) => {
        snapshot = next
        changed()
      })
    },
    read: () => snapshot,
  }
}

function removedTargets(ref: ServedRefs[ServedKind] | null, status: Snapshot<unknown>['status']): RemovedTarget[] {
  if (status !== 'missing' || ref === null) return []
  return ref.kind === 'device' || ref.kind === 'helper' ? [{ kind: ref.kind, targetId: ref.id }] : []
}

export function useWatch<K extends ServedKind>(
  ref: (ServedRefs[K] & { kind: K }) | null,
): Snapshot<HostViews[K]> {
  const host = useWidgetHost()
  const userId = useAuthStore((state) => state.user?.id)
  const identity = JSON.stringify([userId ?? null, ref])
  const store = useMemo(() => {
    const [, watched] = JSON.parse(identity) as [string | null, (ServedRefs[K] & { kind: K }) | null]
    return createStore<K>(host, watched)
  }, [host, identity])
  const snapshot = useSyncExternalStore(store.subscribe, store.read)
  useReportRemovedTargets(removedTargets(ref, snapshot.status))
  return snapshot
}
