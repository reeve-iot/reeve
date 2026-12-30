import { useQuery } from '@tanstack/react-query'
import type { TypedDeviceDetail } from '../../contracts/typedDeviceContracts'
import { DeviceCategory, normalizeDeviceCategory } from './deviceCategory'
import { basicTypedDevicesQueryOptions } from './typedDevicesQuery'

export function useSensorSilence(device: TypedDeviceDetail | undefined): boolean {
  const isSensor = device !== undefined && normalizeDeviceCategory(device.deviceType) === DeviceCategory.Sensor
  const { data: knownToReport = false } = useQuery({
    ...basicTypedDevicesQueryOptions,
    enabled: isSensor,
    select: (devices) => devices.some((listed) => listed.id === device?.id && listed.silent !== true),
  })
  return isSensor && !knownToReport
}
