import { DeviceCategory, normalizeDeviceCategory } from '../devices/deviceCategory'

const HIDDEN_IN_BASIC = new Set<string>([
  DeviceCategory.Coordinator,
  DeviceCategory.Presence,
  DeviceCategory.Unknown,
])

export function isResidentFacingDevice(deviceType: string | null | undefined): boolean {
  const category = normalizeDeviceCategory(deviceType)
  if (category === null) return false
  return !HIDDEN_IN_BASIC.has(category)
}

export function isShownOnStart(device: {
  deviceType: string | null | undefined
  basicTilePreferences?: { visibility: 'auto' | 'shown' | 'hidden' } | null
}): boolean {
  const visibility = device.basicTilePreferences?.visibility ?? 'auto'
  if (visibility === 'shown') return true
  if (visibility === 'hidden') return false
  return isResidentFacingDevice(device.deviceType)
}
