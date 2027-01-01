import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import CircularProgress from '@mui/material/CircularProgress'
import type { TypedDeviceDetail } from '../../../contracts/typedDeviceContracts'
import { DevicePanel } from '../../widget-sdk/react/DevicePanel'
import { useWatch } from '../../widget-sdk/react/useWatch'
import type { DeviceWidget as DeviceWidgetType } from '../types'

interface DeviceWidgetProps {
  widget: DeviceWidgetType
}

function withoutHidden<D extends TypedDeviceDetail>(device: D, hidden: readonly string[]): D {
  if (hidden.length === 0) return device
  return {
    ...device,
    capabilities: device.capabilities?.filter((cap) => !hidden.includes(cap.capabilityKey)),
    availabilityDescriptor: device.availabilityDescriptor
      ? {
          ...device.availabilityDescriptor,
          capabilities: device.availabilityDescriptor.capabilities.filter((cap) => {
            const lastSegment = cap.key.includes('.') ? cap.key.slice(cap.key.lastIndexOf('.') + 1) : cap.key
            return !hidden.includes(cap.key) && !hidden.includes(lastSegment)
          }),
        }
      : device.availabilityDescriptor,
  }
}

export function DeviceWidget({ widget }: DeviceWidgetProps) {
  const device = useWatch({ kind: 'device', id: widget.deviceId })

  if (device.status === 'loading') {
    return (
      <Box sx={{ display: 'flex', justifyContent: 'center', alignItems: 'center', height: '100%', minHeight: 100 }}>
        <CircularProgress size={24} />
      </Box>
    )
  }

  if (device.status === 'missing') return null

  if (device.status === 'failed') {
    return (
      <Box sx={{ p: 2, textAlign: 'center' }}>
        <Typography variant="body2" color="errorText">
          Error loading device
        </Typography>
        <Typography variant="caption" color="textSecondary" sx={{ display: 'block', mt: 0.5 }}>
          ID: {widget.deviceId}
        </Typography>
      </Box>
    )
  }

  return (
    <Box sx={{ height: '100%' }}>
      <DevicePanel
        view={{ ...device.value, model: withoutHidden(device.value.model, widget.hiddenCapabilities) }}
        compact={false}
        showExtraInfo={false}
        liveOnDemand
      />
    </Box>
  )
}
