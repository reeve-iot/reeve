import type { CanonicalCapabilityStateValue } from '../../../contracts/capabilityAvailability'
import type { TypedDeviceDetail, TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import { isSilentDevice, silenceListing } from '../../devices/sensorSilence'
import type { DeviceValue } from '../contract/frame'
import type { DeviceView, HostDeviceView, RoomDeviceView } from '../contract/refs'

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

function valuesOf(device: TypedDeviceSummary | TypedDeviceDetail): Record<string, DeviceValue> {
  return Object.fromEntries(
    Object.entries(device.canonicalState ?? {}).flatMap(([key, entry]) => {
      const value = entry === null ? undefined : valueOf(entry)
      return value === undefined || value === null ? [] : [[key, value] as const]
    }),
  )
}

function commonView(device: TypedDeviceSummary | TypedDeviceDetail, silent: boolean): DeviceView {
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

function deviceView(device: TypedDeviceDetail, silent: boolean, silenceKnown: boolean): HostDeviceView {
  return { ...commonView(device, silent), silenceKnown, model: { ...device, silent } }
}

export function roomDeviceView(device: TypedDeviceSummary, declaredKeys: readonly string[] | null): RoomDeviceView {
  const silent = isSilentDevice(device.deviceType, silenceListing([device], device.id))
  return { ...commonView(device, silent), model: device, declaredKeys }
}

export function createDeviceViewMemo(): (
  device: TypedDeviceDetail,
  silent: boolean,
  silenceKnown: boolean,
) => HostDeviceView {
  let last: { device: TypedDeviceDetail; view: HostDeviceView } | null = null
  return (device, silent, silenceKnown) => {
    if (last?.device !== device || last.view.silent !== silent || last.view.silenceKnown !== silenceKnown) {
      last = { device, view: deviceView(device, silent, silenceKnown) }
    }
    return last.view
  }
}
