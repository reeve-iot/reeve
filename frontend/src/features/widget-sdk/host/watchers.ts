import type { QueryClient } from '@tanstack/react-query'
import { currentSessionGeneration, isSessionGenerationStale } from '../../../lib/queryClient'
import { useRealtimeConnectionStore } from '../../devices/realtimeConnectionStore'
import type { DeviceRef, HostDeviceView } from '../contract/refs'
import type { Snapshot, Stop } from '../contract/sdk'
import { openReading, type Reading } from './readers'

type Listener = (snapshot: Snapshot<HostDeviceView>) => void

interface Watcher {
  generation: number
  listeners: Set<{ listener: Listener }>
  reading: Reading<HostDeviceView> | null
  snapshot: Snapshot<HostDeviceView>
}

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

export function createWatchers(client: QueryClient) {
  const watchers = new Map<string, Watcher>()
  let release: Stop | null = null

  const refresh = (watcher: Watcher) => {
    if (!watcher.reading) return
    const next = watcher.reading.snapshot(isStale())
    if (sameSnapshot(watcher.snapshot, next)) return
    watcher.snapshot = next
    for (const entry of [...watcher.listeners]) {
      if (watcher.listeners.has(entry)) entry.listener(watcher.snapshot)
    }
  }

  const retire = (key: string, watcher: Watcher) => {
    if (watchers.get(key) !== watcher) return
    watchers.delete(key)
    watcher.reading?.close()
    watcher.reading = null
    if (watchers.size === 0) {
      release?.()
      release = null
    }
  }

  const connect = (): Stop => {
    const stopStale = useRealtimeConnectionStore.subscribe(() => watchers.forEach(refresh))
    const stopRemovals = client.getQueryCache().subscribe((event) => {
      if (event.type !== 'removed') return
      for (const [key, watcher] of [...watchers]) {
        if (!watcher.reading?.observes(event.query)) continue
        if (isSessionGenerationStale(watcher.generation)) retire(key, watcher)
        else watcher.reading.reopen(event.query)
      }
    })
    return () => {
      stopStale()
      stopRemovals()
    }
  }

  const open = (key: string, ref: DeviceRef): Watcher => {
    const watcher: Watcher = {
      generation: currentSessionGeneration(),
      listeners: new Set(),
      reading: null,
      snapshot: { status: 'loading' },
    }
    release ??= connect()
    watchers.set(key, watcher)
    watcher.reading = openReading(client, ref, () => refresh(watcher))
    watcher.snapshot = watcher.reading.snapshot(isStale())
    return watcher
  }

  return (ref: DeviceRef, listener: Listener): Stop => {
    const key = `${ref.kind}:${ref.id}`
    const watcher = watchers.get(key) ?? open(key, ref)
    const entry = { listener }
    watcher.listeners.add(entry)
    listener(watcher.snapshot)
    return () => {
      if (watcher.listeners.delete(entry) && watcher.listeners.size === 0) retire(key, watcher)
    }
  }
}
