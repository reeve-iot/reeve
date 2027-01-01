import type { QueryClient } from '@tanstack/react-query'
import type { WidgetHost } from '../contract/sdk'
import { createAct } from './act'
import { createWatchers, type Watch } from './watchers'

export interface ServedHost extends Pick<WidgetHost, 'act'> {
  watch: Watch
}

const hosts = new WeakMap<QueryClient, ServedHost>()

export function widgetHostFor(client: QueryClient): ServedHost {
  const existing = hosts.get(client)
  if (existing) return existing
  const host: ServedHost = { watch: createWatchers(client), act: createAct(client) }
  hosts.set(client, host)
  return host
}
