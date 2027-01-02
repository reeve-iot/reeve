import { QueryObserver, type QueryClient } from '@tanstack/react-query'
import { isRemovedTarget } from '../../../lib/missingReferences'
import { deviceQueryOptions } from '../../devices/joinedDeviceRead'
import type { DeviceRef, HostDeviceView } from '../contract/refs'
import { createDeviceViewMemo } from './deviceView'
import { observe, type Reading } from './reading'

export function openDeviceReading(client: QueryClient, changed: () => void, { id }: DeviceRef): Reading<HostDeviceView> {
  const viewOf = createDeviceViewMemo()
  const device = observe(() => new QueryObserver(client, deviceQueryOptions(id)), changed)

  return {
    snapshot: (stale) => {
      const { data, error } = device.result()
      if (error) return isRemovedTarget(error) ? { status: 'missing' } : { status: 'failed', message: error.message }
      if (!data) return { status: 'loading' }
      return { status: 'ready', value: viewOf(data), stale }
    },
    observes: device.observes,
    reopen: device.reopen,
    close: device.close,
  }
}
