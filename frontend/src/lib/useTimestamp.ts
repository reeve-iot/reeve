import { useSyncExternalStore } from 'react'
import { formatTimestamp, type TimestampOptions } from './formatDate'

const TICK_MS = 30_000
const listeners = new Set<() => void>()
let timer: ReturnType<typeof setInterval> | null = null

function notifyAll() {
  listeners.forEach((notify) => notify())
}

function onVisibilityChange() {
  if (document.visibilityState === 'visible') notifyAll()
}

function subscribe(listener: () => void): () => void {
  listeners.add(listener)
  if (timer === null) {
    timer = setInterval(notifyAll, TICK_MS)
    document.addEventListener('visibilitychange', onVisibilityChange)
  }
  return () => {
    listeners.delete(listener)
    if (listeners.size === 0 && timer !== null) {
      clearInterval(timer)
      timer = null
      document.removeEventListener('visibilitychange', onVisibilityChange)
    }
  }
}

export function useTimestamp(value: string | number | Date | null | undefined, options: Omit<TimestampOptions, 'now'> = {}): string {
  const instant = value instanceof Date ? value.getTime() : value
  return useSyncExternalStore(subscribe, () => formatTimestamp(instant, options))
}

export function useHasPassed(value: string | null | undefined): boolean {
  return useSyncExternalStore(subscribe, () => Boolean(value) && Date.parse(value as string) <= Date.now())
}
