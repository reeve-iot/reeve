import { memo } from 'react'
import { DeviceListCard } from '../components/DeviceListCard'
import { physicalDeviceCardModel } from '../components/deviceListCardModel'
import type { PhysicalDeviceSummaryResponse } from '../../../contracts/physicalDevices'

export const PhysicalDeviceCard = memo(function PhysicalDeviceCard({
  device,
}: {
  device: PhysicalDeviceSummaryResponse
}) {
  return <DeviceListCard model={physicalDeviceCardModel(device)} />
})
