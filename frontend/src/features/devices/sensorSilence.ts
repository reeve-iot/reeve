import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { DeviceCategory, normalizeDeviceCategory } from './deviceCategory'

export type SilenceListing = 'unlisted' | 'silent' | 'reporting'

function isSensorType(deviceType: string | undefined): boolean {
  return normalizeDeviceCategory(deviceType) === DeviceCategory.Sensor
}

function isDetectorType(deviceType: string | undefined): boolean {
  const category = normalizeDeviceCategory(deviceType)
  return category === DeviceCategory.SmokeCoDetector || category === DeviceCategory.GasDetector
}

export function silenceDependsOnListing(deviceType: string | undefined): boolean {
  return isSensorType(deviceType) || isDetectorType(deviceType)
}

export function silenceListing(devices: readonly TypedDeviceSummary[], deviceId: string | undefined): SilenceListing {
  const listed = devices.find((entry) => entry.id === deviceId)
  if (listed === undefined) return 'unlisted'
  return listed.silent === true ? 'silent' : 'reporting'
}

export function isSilentDevice(deviceType: string | undefined, listing: SilenceListing): boolean {
  return (
    (isSensorType(deviceType) && listing !== 'reporting') || (isDetectorType(deviceType) && listing === 'silent')
  )
}
