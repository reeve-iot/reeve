import { QueryObserver, type QueryClient } from '@tanstack/react-query'
import type { TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import { typedDeviceQueryOptions } from '../../devices/joinedDeviceRead'
import { BASIC_AVAILABILITY_REFETCH_MS, basicTypedDevicesQueryOptions } from '../../devices/typedDevicesQuery'
import { isUndescribedSensor } from '../../devices/undescribedSensor'
import type { RoomDevicesRef, RoomDeviceView } from '../contract/refs'
import { roomDeviceView } from './deviceView'
import { keepById, observe, type Reading } from './reading'

function observeDetail(client: QueryClient, id: string, changed: () => void) {
  return observe(
    () =>
      new QueryObserver(client, {
        ...typedDeviceQueryOptions(id),
        refetchInterval: (query) => (query.state.status === 'error' ? BASIC_AVAILABILITY_REFETCH_MS : false),
      }),
    changed,
  )
}

export function openRoomDevicesReading(
  client: QueryClient,
  changed: () => void,
  { roomId }: RoomDevicesRef,
): Reading<RoomDeviceView[]> {
  const details = new Map<string, ReturnType<typeof observeDetail>>()
  let value: RoomDeviceView[] = []

  const inRoom = (devices: readonly TypedDeviceSummary[]) => devices.filter((device) => device.roomId === roomId)

  const followSensors = () => {
    const devices = list.result().data
    if (!devices) return
    const wanted = new Set(inRoom(devices).filter(isUndescribedSensor).map((device) => device.id))
    for (const [id, detail] of details) {
      if (wanted.has(id)) continue
      detail.close()
      details.delete(id)
    }
    for (const id of wanted) {
      if (!details.has(id)) details.set(id, observeDetail(client, id, changed))
    }
  }

  const list = observe(
    () => new QueryObserver(client, basicTypedDevicesQueryOptions),
    () => {
      followSensors()
      changed()
    },
  )
  followSensors()

  const declaredKeys = (id: string) =>
    details.get(id)?.result().data?.capabilities.map((capability) => capability.capabilityKey) ?? null

  return {
    snapshot: (stale) => {
      const { data, error } = list.result()
      if (error) return { status: 'failed', message: error.message }
      if (!data) return { status: 'loading' }
      value = keepById(value, inRoom(data).map((device) => roomDeviceView(device, declaredKeys(device.id))))
      return { status: 'ready', value, stale }
    },
    observes: (query) => list.observes(query) || [...details.values()].some((detail) => detail.observes(query)),
    reopen: (query) => {
      if (list.observes(query)) list.reopen()
      else [...details.values()].find((detail) => detail.observes(query))?.reopen()
    },
    close: () => {
      list.close()
      for (const detail of details.values()) detail.close()
    },
  }
}
