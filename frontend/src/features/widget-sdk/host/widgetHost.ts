import type { QueryClient } from '@tanstack/react-query'
import type { DeviceRef, ViewOf } from '../contract/refs'
import type { Snapshot, Stop } from '../contract/sdk'
import { createWatchers } from './watchers'

export interface DeviceWatchHost {
  watch: (ref: DeviceRef, listener: (snapshot: Snapshot<ViewOf<DeviceRef>>) => void) => Stop
}

const hosts = new WeakMap<QueryClient, DeviceWatchHost>()

export function widgetHostFor(client: QueryClient): DeviceWatchHost {
  const existing = hosts.get(client)
  if (existing) return existing
  const host: DeviceWatchHost = { watch: createWatchers(client) }
  hosts.set(client, host)
  return host
}
