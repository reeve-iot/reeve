import { useQuery } from '@tanstack/react-query'
import type { TypedDeviceDetail } from '../../contracts/typedDeviceContracts'
import { isSilentDevice, silenceDependsOnListing, silenceListing, type SilenceListing } from './sensorSilence'
import { basicTypedDevicesQueryOptions } from './typedDevicesQuery'

export function useSensorSilence(device: TypedDeviceDetail | undefined): boolean {
  const { data: listing = 'unlisted' } = useQuery({
    ...basicTypedDevicesQueryOptions,
    enabled: silenceDependsOnListing(device?.deviceType),
    select: (devices): SilenceListing => silenceListing(devices, device?.id),
  })
  return isSilentDevice(device?.deviceType, listing)
}
