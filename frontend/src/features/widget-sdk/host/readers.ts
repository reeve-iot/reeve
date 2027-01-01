import { notifyManager, QueryObserver, type Query, type QueryClient, type QueryObserverResult } from '@tanstack/react-query'
import { isRemovedTarget } from '../../../lib/missingReferences'
import { typedDeviceQueryOptions } from '../../devices/joinedDeviceRead'
import { isSilentDevice, silenceDependsOnListing, silenceListing } from '../../devices/sensorSilence'
import { basicTypedDevicesQueryOptions } from '../../devices/typedDevicesQuery'
import type { DeviceRef, HostDeviceView } from '../contract/refs'
import type { Snapshot } from '../contract/sdk'
import { createDeviceViewMemo } from './deviceView'

export interface Reading<V> {
  snapshot: (stale: boolean) => Snapshot<V>
  observes: (query: Query) => boolean
  reopen: (query: Query) => void
  close: () => void
}

interface ObserverLike<T> {
  subscribe: (listener: () => void) => () => void
  getCurrentResult: () => QueryObserverResult<T>
  getCurrentQuery: () => object
}

function observe<T>(create: () => ObserverLike<T>, changed: () => void) {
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

function openDeviceReading(client: QueryClient, id: string, changed: () => void): Reading<HostDeviceView> {
  const viewOf = createDeviceViewMemo()
  let list: ReturnType<typeof observeList> | null = null

  const observeList = () => observe(() => new QueryObserver(client, basicTypedDevicesQueryOptions), changed)

  const followSilence = () => {
    const device = detail.result().data
    if (!device) return
    const needed = silenceDependsOnListing(device.deviceType)
    if (needed && !list) list = observeList()
    if (!needed && list) {
      list.close()
      list = null
    }
  }

  const detail = observe(
    () => new QueryObserver(client, typedDeviceQueryOptions(id)),
    () => {
      followSilence()
      changed()
    },
  )
  followSilence()

  return {
    snapshot: (stale) => {
      const { data, error } = detail.result()
      if (error) return isRemovedTarget(error) ? { status: 'missing' } : { status: 'failed', message: error.message }
      if (!data) return { status: 'loading' }
      const listing = silenceListing(list?.result().data ?? [], data.id)
      return { status: 'ready', value: viewOf(data, isSilentDevice(data.deviceType, listing)), stale }
    },
    observes: (query) => detail.observes(query) || (list?.observes(query) ?? false),
    reopen: (query) => {
      if (detail.observes(query)) detail.reopen()
      else list?.reopen()
    },
    close: () => {
      detail.close()
      list?.close()
    },
  }
}

export function openReading(client: QueryClient, ref: DeviceRef, changed: () => void): Reading<HostDeviceView> {
  switch (ref.kind) {
    case 'device':
      return openDeviceReading(client, ref.id, changed)
  }
}
