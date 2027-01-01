import type { QueryClient } from '@tanstack/react-query'
import type {
  DeviceRef,
  HelperRef,
  HomeRef,
  HostViews,
  RoomDevicesRef,
  RoomsRef,
  ScenesRef,
} from '../contract/refs'
import { openDeviceReading } from './deviceReading'
import { openHelperReading } from './helperReading'
import { openHomeReading, openRoomsReading, openScenesReading } from './listReadings'
import type { Reading } from './reading'
import { openRoomDevicesReading } from './roomDevicesReading'

export interface ServedRefs {
  device: DeviceRef
  roomDevices: RoomDevicesRef
  rooms: RoomsRef
  helper: HelperRef
  scenes: ScenesRef
  home: HomeRef
}

export type ServedKind = keyof ServedRefs

type Openers = {
  [K in ServedKind]: (client: QueryClient, changed: () => void, ref: ServedRefs[K]) => Reading<HostViews[K]>
}

export const readers: Openers = {
  device: openDeviceReading,
  roomDevices: openRoomDevicesReading,
  rooms: openRoomsReading,
  helper: openHelperReading,
  scenes: openScenesReading,
  home: openHomeReading,
}

export function refKey(ref: ServedRefs[ServedKind]): string {
  switch (ref.kind) {
    case 'device':
    case 'helper':
      return ref.id
    case 'roomDevices':
      return ref.roomId
    case 'rooms':
    case 'scenes':
    case 'home':
      return ''
  }
}
