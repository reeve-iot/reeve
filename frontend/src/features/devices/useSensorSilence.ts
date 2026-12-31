import { useQuery } from '@tanstack/react-query'
import type { TypedDeviceDetail } from '../../contracts/typedDeviceContracts'
import { DeviceCategory, normalizeDeviceCategory } from './deviceCategory'
import { basicTypedDevicesQueryOptions } from './typedDevicesQuery'

type Listing = 'unlisted' | 'silent' | 'reporting'

export function useSensorSilence(device: TypedDeviceDetail | undefined): boolean {
  const category = normalizeDeviceCategory(device?.deviceType)
  const isSensor = category === DeviceCategory.Sensor
  const isDetector = category === DeviceCategory.SmokeCoDetector || category === DeviceCategory.GasDetector
  const { data: listing = 'unlisted' } = useQuery({
    ...basicTypedDevicesQueryOptions,
    enabled: isSensor || isDetector,
    select: (devices): Listing => {
      const listed = devices.find((entry) => entry.id === device?.id)
      if (listed === undefined) return 'unlisted'
      return listed.silent === true ? 'silent' : 'reporting'
    },
  })
  return (isSensor && listing !== 'reporting') || (isDetector && listing === 'silent')
}
