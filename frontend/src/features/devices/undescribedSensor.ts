import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { DeviceCategory, normalizeDeviceCategory } from './deviceCategory'

export function isUndescribedSensor(device: TypedDeviceSummary): boolean {
  return device.availabilityDescriptor == null && normalizeDeviceCategory(device.deviceType) === DeviceCategory.Sensor
}
