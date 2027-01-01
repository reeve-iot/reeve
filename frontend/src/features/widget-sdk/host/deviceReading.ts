import { QueryObserver, type QueryClient } from '@tanstack/react-query'
import { isRemovedTarget } from '../../../lib/missingReferences'
import { typedDeviceQueryOptions } from '../../devices/joinedDeviceRead'
import { isSilentDevice, silenceDependsOnListing, silenceListing } from '../../devices/sensorSilence'
import { basicTypedDevicesQueryOptions } from '../../devices/typedDevicesQuery'
import type { DeviceRef, HostDeviceView } from '../contract/refs'
import { createDeviceViewMemo } from './deviceView'
import { observe, type Reading } from './reading'

export function openDeviceReading(client: QueryClient, changed: () => void, { id }: DeviceRef): Reading<HostDeviceView> {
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
      const known = !silenceDependsOnListing(data.deviceType) || (list?.result().isFetched ?? false)
      return { status: 'ready', value: viewOf(data, isSilentDevice(data.deviceType, listing), known), stale }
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
