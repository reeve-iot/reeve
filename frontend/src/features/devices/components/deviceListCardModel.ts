import type { TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import type { LogicalDevice } from '../../../contracts/generated/devices'
import type { PhysicalDeviceSummaryResponse } from '../../../contracts/physicalDevices'
import { toControlPanelDevice } from '../physical/physicalDeviceAdapter'

export interface DeviceListCardModel {
  testId: string
  name: string
  deviceType: string
  isRetired: boolean
  detailPath: string
  roomName: string | null
  externalId: string | null
  freshness: string | null
  health: string | null
  favouriteDeviceId: string | null
  lastSeenAtUtc: string | null
  canControl: boolean
  controlDevice: TypedDeviceSummary | null
  commandLayer: 'logical' | 'physical'
  logicalDeviceId: string
}

export function physicalDeviceCardModel(device: PhysicalDeviceSummaryResponse): DeviceListCardModel {
  return {
    testId: 'physical-device-card',
    name: device.displayName,
    deviceType: device.deviceType,
    isRetired: false,
    detailPath: `/app/devices/sources/${device.deviceSourceId}`,
    roomName: device.roomName ?? null,
    externalId: device.externalId,
    freshness: device.freshness,
    health: device.health,
    favouriteDeviceId: null,
    lastSeenAtUtc: device.lastSeenAtUtc,
    canControl: device.effectiveAccess.canControl,
    controlDevice: device.deviceType ? toControlPanelDevice(device) : null,
    commandLayer: 'physical',
    logicalDeviceId: device.logicalDeviceId,
  }
}

export function logicalDeviceCardModel(
  device: LogicalDevice,
  roomName: string | null,
  typed: TypedDeviceSummary | undefined,
): DeviceListCardModel {
  const activeSource = device.sources.find((source) => source.id === device.activeSourceId)

  return {
    testId: 'logical-device-card',
    name: device.friendlyName,
    deviceType: device.deviceType,
    isRetired: Boolean(device.retiredAtUtc),
    detailPath: `/app/logical-devices/${device.id}`,
    roomName,
    externalId: null,
    freshness: typed?.freshness ?? null,
    health: activeSource?.health ?? null,
    favouriteDeviceId: device.id,
    lastSeenAtUtc: activeSource?.lastSeenAtUtc ?? null,
    canControl: typed?.effectiveAccess.canControl ?? true,
    controlDevice: typed ?? null,
    commandLayer: 'logical',
    logicalDeviceId: device.id,
  }
}
