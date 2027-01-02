import { DeviceCategory, normalizeDeviceCategory } from './deviceCategory'

const CAN_BE_SILENT: ReadonlySet<string> = new Set([
  DeviceCategory.Sensor,
  DeviceCategory.SmokeCoDetector,
  DeviceCategory.GasDetector,
])

export function isSilentDevice(device: { deviceType: string; silent?: boolean }): boolean {
  const category = normalizeDeviceCategory(device.deviceType)
  return device.silent === true && category !== null && CAN_BE_SILENT.has(category)
}
