import type { CanonicalCapabilityStateValue } from '../../../contracts/capabilityAvailability'
import { isSilentDevice } from '../../devices/sensorSilence'
import type { DeviceValue } from '../contract/frame'
import type { DeviceView, HostDeviceView, RoomDeviceView } from '../contract/refs'
import type { Device } from '../../devices/deviceStore'

function valueOf(entry: CanonicalCapabilityStateValue): DeviceValue | null | undefined {
  switch (entry.kind) {
    case 'Toggle':
      return entry.toggle
    case 'Number':
      return entry.number
    case 'Enum':
    case 'Text':
    case 'OpenEnum':
      return entry.text
    case 'Color':
      return entry.color
    default:
      return undefined
  }
}

function valuesOf(device: Device): Record<string, DeviceValue> {
  return Object.fromEntries(
    Object.entries(device.canonicalState ?? {}).flatMap(([key, entry]) => {
      const value = entry === null ? undefined : valueOf(entry)
      return value === undefined || value === null ? [] : [[key, value] as const]
    }),
  )
}

function commonView(device: Device, silent: boolean): DeviceView {
  return {
    id: device.id,
    name: device.friendlyName,
    roomId: device.roomId,
    roomName: device.roomName,
    type: device.deviceType,
    availability: device.availability,
    freshness: device.freshness,
    silent,
    canControl: device.effectiveAccess.canControl,
    descriptor: device.availabilityDescriptor ?? null,
    values: valuesOf(device),
  }
}

function deviceView(device: Device): HostDeviceView {
  const silent = isSilentDevice(device)
  return { ...commonView(device, silent), model: { ...device, silent } }
}

export function roomDeviceView(device: Device): RoomDeviceView {
  return { ...commonView(device, isSilentDevice(device)), model: device }
}

export function createDeviceViewMemo(): (device: Device) => HostDeviceView {
  let last: { device: Device; view: HostDeviceView } | null = null
  return (device) => {
    if (last?.device !== device) last = { device, view: deviceView(device) }
    return last.view
  }
}
