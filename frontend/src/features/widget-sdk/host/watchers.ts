import type { QueryClient } from '@tanstack/react-query'
import { currentSessionGeneration, isSessionGenerationStale } from '../../../lib/queryClient'
import { useAuthStore } from '../../auth/authStore'
import { useRealtimeConnectionStore } from '../../devices/realtimeConnectionStore'
import type { HostViews } from '../contract/refs'
import type { Snapshot, Stop } from '../contract/sdk'
import { readers, refKey, type ServedKind, type ServedRefs } from './readers'
import type { Reading } from './reading'

export type Watch = <K extends ServedKind>(
  ref: ServedRefs[K] & { kind: K },
  listener: (snapshot: Snapshot<HostViews[K]>) => void,
) => Stop

interface LiveWatcher {
  generation: number
  reading: () => Pick<Reading<unknown>, 'observes' | 'reopen' | 'permissionsChanged'> | null
  refresh: () => void
  retire: () => void
}

interface Watcher<V> extends LiveWatcher {
  add: (listener: (snapshot: Snapshot<V>) => void) => Stop
}

type WatchersByKind = { [K in ServedKind]: Map<string, Watcher<HostViews[K]>> }

function isStale(): boolean {
  return useRealtimeConnectionStore.getState().upToDateUntil !== null
}

function sameSnapshot<T>(left: Snapshot<T>, right: Snapshot<T>): boolean {
  switch (left.status) {
    case 'ready':
      return right.status === 'ready' && left.value === right.value && left.stale === right.stale
    case 'failed':
      return right.status === 'failed' && left.message === right.message
    default:
      return left.status === right.status
  }
}

function createWatcher<V>(open: (changed: () => void) => Reading<V>, retired: () => void): Watcher<V> {
  const listeners = new Set<{ listener: (snapshot: Snapshot<V>) => void }>()
  let reading: Reading<V> | null = null
  let snapshot: Snapshot<V> = { status: 'loading' }

  const refresh = () => {
    if (!reading) return
    const next = reading.snapshot(isStale())
    if (sameSnapshot(snapshot, next)) return
    snapshot = next
    const present = Array.from(listeners)
    for (const entry of present) {
      if (listeners.has(entry)) entry.listener(snapshot)
    }
  }

  const retire = () => {
    if (!reading) return
    retired()
    reading.close()
    reading = null
  }

  reading = open(refresh)
  snapshot = reading.snapshot(isStale())

  return {
    generation: currentSessionGeneration(),
    reading: () => reading,
    refresh,
    retire,
    add: (listener) => {
      const entry = { listener }
      listeners.add(entry)
      listener(snapshot)
      return () => {
        if (listeners.delete(entry) && listeners.size === 0) retire()
      }
    },
  }
}

export function createWatchers(client: QueryClient): Watch {
  const byKind: WatchersByKind = {
    device: new Map(),
    roomDevices: new Map(),
    rooms: new Map(),
    helper: new Map(),
    scenes: new Map(),
    home: new Map(),
    cameraMotion: new Map(),
  }
  const live = new Set<LiveWatcher>()
  let release: Stop | null = null

  const connect = (): Stop => {
    const stopStale = useRealtimeConnectionStore.subscribe(() => live.forEach((watcher) => watcher.refresh()))
    const stopPermissions = useAuthStore.subscribe(() => {
      const present = Array.from(live)
      for (const watcher of present) {
        if (isSessionGenerationStale(watcher.generation)) {
          watcher.retire()
          continue
        }
        watcher.reading()?.permissionsChanged?.()
        watcher.refresh()
      }
    })
    const stopRemovals = client.getQueryCache().subscribe((event) => {
      if (event.type !== 'removed') return
      const present = Array.from(live)
      for (const watcher of present) {
        const reading = watcher.reading()
        if (!reading?.observes(event.query)) continue
        if (isSessionGenerationStale(watcher.generation)) watcher.retire()
        else reading.reopen(event.query)
      }
    })
    return () => {
      stopStale()
      stopPermissions()
      stopRemovals()
    }
  }

  const open = <K extends ServedKind>(kind: K, ref: ServedRefs[K], key: string): Watcher<HostViews[K]> => {
    release ??= connect()
    const watchers: Map<string, Watcher<HostViews[K]>> = byKind[kind]
    const watcher: Watcher<HostViews[K]> = createWatcher(
      (changed) => readers[kind](client, changed, ref),
      () => {
        watchers.delete(key)
        live.delete(watcher)
        if (live.size > 0) return
        release?.()
        release = null
      },
    )
    watchers.set(key, watcher)
    live.add(watcher)
    return watcher
  }

  return <K extends ServedKind>(
    ref: ServedRefs[K] & { kind: K },
    listener: (snapshot: Snapshot<HostViews[K]>) => void,
  ): Stop => {
    const kind: K = ref.kind
    const key = refKey(ref)
    const watchers: Map<string, Watcher<HostViews[K]>> = byKind[kind]
    return (watchers.get(key) ?? open(kind, ref, key)).add(listener)
  }
}
