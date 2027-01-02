import type { QueryClient } from '@tanstack/react-query'
import { observeDevices } from '../../devices/deviceTable'
import { basicDeviceListQueryOptions } from '../../devices/typedDevicesQuery'
import type { RoomDevicesRef, RoomDeviceView } from '../contract/refs'
import { roomDeviceView } from './deviceView'
import { keepById, observe, type Reading } from './reading'

export function openRoomDevicesReading(
  client: QueryClient,
  changed: () => void,
  { roomId }: RoomDevicesRef,
): Reading<RoomDeviceView[]> {
  let value: RoomDeviceView[] = []
  const list = observe(() => observeDevices(client, basicDeviceListQueryOptions), changed)

  return {
    snapshot: (stale) => {
      const { data, error } = list.result()
      if (error) return { status: 'failed', message: error.message }
      if (!data) return { status: 'loading' }
      value = keepById(value, data.filter((device) => device.roomId === roomId).map(roomDeviceView))
      return { status: 'ready', value, stale }
    },
    observes: list.observes,
    reopen: list.reopen,
    close: list.close,
  }
}
