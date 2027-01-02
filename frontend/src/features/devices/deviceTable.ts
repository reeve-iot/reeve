import { useSyncExternalStore } from 'react'
import {
  notifyManager,
  QueryObserver,
  useQuery,
  useQueryClient,
  type Query,
  type QueryCacheNotifyEvent,
  type QueryClient,
} from '@tanstack/react-query'
import { queryKeys } from '../../lib/queryKeys'
import { isDeviceEntry, type Device } from './deviceStore'
import { deviceListQueryOptions } from './typedDevicesQuery'

interface DeviceTable {
  subscribe: (listener: () => void) => () => void
  read: () => Device[] | undefined
}

const tables = new WeakMap<QueryClient, DeviceTable>()

const CHANGES: ReadonlySet<QueryCacheNotifyEvent['type']> = new Set(['added', 'removed', 'updated'])

function isList(query: Query): boolean {
  return query.queryKey.length === 1 && query.queryKey[0] === queryKeys.typedDevices[0]
}

function sameRows(left: readonly Device[], right: readonly Device[]): boolean {
  return left.length === right.length && left.every((device, index) => device === right[index])
}

function createDeviceTable(client: QueryClient): DeviceTable {
  const listeners = new Set<() => void>()
  let listed = new Set<unknown>()
  let rows: Device[] | undefined
  let dirty = true
  let announcing = false

  const announce = () => {
    if (announcing) return
    announcing = true
    notifyManager.schedule(() => {
      announcing = false
      for (const listener of listeners) listener()
    })
  }

  client.getQueryCache().subscribe(({ type, query }) => {
    if (!CHANGES.has(type)) return
    if (!isList(query) && !(isDeviceEntry(query) && listed.has(query.queryKey[1]))) return
    dirty = true
    announce()
  })

  const rebuild = () => {
    const ids = client.getQueryData<string[]>(queryKeys.typedDevices)
    listed = new Set(ids)
    if (!ids) {
      rows = undefined
      return
    }
    const next = ids.flatMap((id) => client.getQueryData<Device>(queryKeys.typedDevice(id)) ?? [])
    if (!rows || !sameRows(rows, next)) rows = next
  }

  return {
    subscribe: (listener) => {
      listeners.add(listener)
      return () => {
        listeners.delete(listener)
      }
    },
    read: () => {
      if (dirty) {
        dirty = false
        rebuild()
      }
      return rows
    },
  }
}

function deviceTable(client: QueryClient): DeviceTable {
  const known = tables.get(client)
  if (known) return known
  const table = createDeviceTable(client)
  tables.set(client, table)
  return table
}

export function useDevices(options: typeof deviceListQueryOptions = deviceListQueryOptions) {
  const table = deviceTable(useQueryClient())
  const { error, isError, isLoadingError, isLoading, isPending, isSuccess, refetch } = useQuery(options)
  const data = useSyncExternalStore(table.subscribe, table.read)
  return { data, error, isError, isLoadingError, isLoading, isPending, isSuccess, refetch }
}

export function observeDevices(client: QueryClient, options: typeof deviceListQueryOptions) {
  const list = new QueryObserver(client, options)
  const table = deviceTable(client)
  return {
    subscribe: (listener: () => void) => {
      const stops = [list.subscribe(listener), table.subscribe(listener)]
      return () => {
        for (const stop of stops) stop()
      }
    },
    getCurrentResult: () => ({ data: table.read(), error: list.getCurrentResult().error }),
    getCurrentQuery: () => list.getCurrentQuery(),
  }
}
