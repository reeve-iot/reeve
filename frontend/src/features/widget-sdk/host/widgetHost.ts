import type { QueryClient } from '@tanstack/react-query'
import { createWatchers, type Watch } from './watchers'

export interface WatchHost {
  watch: Watch
}

const hosts = new WeakMap<QueryClient, WatchHost>()

export function widgetHostFor(client: QueryClient): WatchHost {
  const existing = hosts.get(client)
  if (existing) return existing
  const host: WatchHost = { watch: createWatchers(client) }
  hosts.set(client, host)
  return host
}
