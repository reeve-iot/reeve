import type { CanonicalCapabilityStateValue } from '../../../contracts/capabilityAvailability'
import type { TypedDeviceDetail } from '../../../contracts/typedDeviceContracts'
import type { HostDeviceView } from '../contract/refs'

function valueOf(entry: CanonicalCapabilityStateValue): unknown {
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

function valuesOf(device: TypedDeviceDetail): Record<string, unknown> {
  return Object.fromEntries(
    Object.entries(device.canonicalState ?? {}).flatMap(([key, entry]) => {
      const value = entry === null ? undefined : valueOf(entry)
      return value === undefined || value === null ? [] : [[key, value]]
    }),
  )
}

function deviceView(device: TypedDeviceDetail, silent: boolean): HostDeviceView {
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
    model: { ...device, silent },
  }
}

export function createDeviceViewMemo(): (device: TypedDeviceDetail, silent: boolean) => HostDeviceView {
  let last: { device: TypedDeviceDetail; view: HostDeviceView } | null = null
  return (device, silent) => {
    if (last?.device !== device || last.view.silent !== silent) last = { device, view: deviceView(device, silent) }
    return last.view
  }
}
