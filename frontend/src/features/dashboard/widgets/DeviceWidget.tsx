import { useQuery } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import CircularProgress from '@mui/material/CircularProgress'
import { queryKeys } from '../../../lib/queryKeys'
import { apiClient } from '../../../lib/api'
import { DeviceControlPanel } from '../../devices/DeviceControlPanel'
import { useSensorSilence } from '../../devices/useSensorSilence'
import type { TypedDeviceSummary, TypedDeviceDetail } from '../../../contracts/typedDeviceContracts'
import type { DeviceWidget as DeviceWidgetType } from '../types'
import { useReportRemovedTargets } from '../removedTargets'
import { isRemovedTarget } from '../../../lib/missingReferences'

interface DeviceWidgetProps {
  widget: DeviceWidgetType
}

export function DeviceWidget({ widget }: DeviceWidgetProps) {
  const { data: device, isLoading, error } = useQuery({
    queryKey: queryKeys.typedDevice(widget.deviceId),
    queryFn: ({ signal }) => apiClient.devices.getTypedDevice(widget.deviceId, signal),
  })

  const silent = useSensorSilence(device)

  const removed = isRemovedTarget(error)
  useReportRemovedTargets(removed ? [{ kind: 'device', targetId: widget.deviceId }] : [])

  if (isLoading) {
    return (
      <Box sx={{ display: 'flex', justifyContent: 'center', alignItems: 'center', height: '100%', minHeight: 100 }}>
        <CircularProgress size={24} />
      </Box>
    )
  }

  if (removed) return null

  if (error || !device) {
    return (
      <Box sx={{ p: 2, textAlign: 'center' }}>
        <Typography variant="body2" color="errorText">
          {error ? 'Error loading device' : 'Device not found'}
        </Typography>
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 0.5 }}>
          ID: {widget.deviceId}
        </Typography>
      </Box>
    )
  }

  const visibleDevice: TypedDeviceSummary | TypedDeviceDetail =
    widget.hiddenCapabilities.length === 0
      ? device
      : {
          ...device,
          capabilities: device.capabilities?.filter(
            (cap) => !widget.hiddenCapabilities.includes(cap.capabilityKey),
          ),
          availabilityDescriptor: device.availabilityDescriptor
            ? {
                ...device.availabilityDescriptor,
                capabilities: device.availabilityDescriptor.capabilities.filter((cap) => {
                  const lastSegment = cap.key.includes('.')
                    ? cap.key.slice(cap.key.lastIndexOf('.') + 1)
                    : cap.key
                  return (
                    !widget.hiddenCapabilities.includes(cap.key) &&
                    !widget.hiddenCapabilities.includes(lastSegment)
                  )
                }),
              }
            : device.availabilityDescriptor,
        }

  return (
    <Box sx={{ height: '100%' }}>
      <DeviceControlPanel
        device={{ ...visibleDevice, silent }}
        canControl={device.effectiveAccess.canControl}
        compact={false}
        showExtraInfo={false}
        liveOnDemand
      />
    </Box>
  )
}
