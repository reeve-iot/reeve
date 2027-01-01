import { expect, vi } from 'vitest'
import type { HostViews } from '../features/widget-sdk/contract/refs'
import type { Snapshot, Stop } from '../features/widget-sdk/contract/sdk'
import type { ServedKind, ServedRefs } from '../features/widget-sdk/host/readers'
import { widgetHostFor } from '../features/widget-sdk/host/widgetHost'
import { useAuthStore } from '../features/auth/authStore'
import { queryClient } from '../lib/queryClient'
import { buildUser } from './fixtures'

const stops: Stop[] = []

export function watchRef<K extends ServedKind>(ref: ServedRefs[K] & { kind: K }) {
  const seen: Snapshot<HostViews[K]>[] = []
  const stop = widgetHostFor(queryClient).watch<K>(ref, (snapshot) => seen.push(snapshot))
  stops.push(stop)
  return { seen, stop, last: () => seen[seen.length - 1] }
}

export function stopWatching(): void {
  for (const stop of stops.splice(0)) stop()
}

export function valueOf<T>(snapshot: Snapshot<T>): T {
  if (snapshot.status !== 'ready') throw new Error(`Snapshot is ${snapshot.status}`)
  return snapshot.value
}

export async function readyValue<T>(watched: { last: () => Snapshot<T> }): Promise<T> {
  await vi.waitFor(() => expect(watched.last().status).toBe('ready'))
  return valueOf(watched.last())
}

export function signInWith(...permissions: string[]): void {
  useAuthStore.setState({ status: 'authenticated', user: buildUser(permissions) })
}

export function observerCount(queryKey: readonly unknown[]): number {
  return queryClient.getQueryCache().find({ queryKey, exact: true })?.getObserversCount() ?? 0
}
