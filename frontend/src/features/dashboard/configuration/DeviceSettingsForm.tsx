import Box from '@mui/material/Box'
import CircularProgress from '@mui/material/CircularProgress'
import FormControlLabel from '@mui/material/FormControlLabel'
import Checkbox from '@mui/material/Checkbox'
import FormGroup from '@mui/material/FormGroup'
import Typography from '@mui/material/Typography'
import { useQuery } from '@tanstack/react-query'
import { deviceQueryOptions } from '../../devices/joinedDeviceRead'
import type { DeviceWidget } from '../types'
import type { SettingsFormProps } from '../definitions/widgetDefinition'

function HiddenCapabilities({ draft: d, onChange }: SettingsFormProps<DeviceWidget>) {
  const { data: device, isError } = useQuery(deviceQueryOptions(d.deviceId))
  const update = (updates: Partial<DeviceWidget>) => onChange({ ...d, ...updates })
  const capabilities = device?.details?.capabilities
  if (!capabilities) {
    return isError ? (
      <Typography variant="caption" color="errorText">
        Device capabilities unavailable.
      </Typography>
    ) : (
      <CircularProgress size={20} aria-label="Loading capabilities" />
    )
  }
  if (capabilities.length === 0) {
    return (
      <Typography variant="caption" color="textSecondary">
        No capabilities found for this device.
      </Typography>
    )
  }
  return capabilities.map((cap) => (
    <FormControlLabel
      key={cap.capabilityKey}
      control={
        <Checkbox
          checked={d.hiddenCapabilities.includes(cap.capabilityKey)}
          onChange={(e) => {
            const next = e.target.checked
              ? [...d.hiddenCapabilities, cap.capabilityKey]
              : d.hiddenCapabilities.filter((k) => k !== cap.capabilityKey)
            update({ hiddenCapabilities: next })
          }}
        />
      }
      label={cap.displayName}
    />
  ))
}

export function DeviceSettingsForm(props: SettingsFormProps<DeviceWidget>) {
  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
      <Typography variant="subtitle2">Capabilities to hide</Typography>
      <FormGroup>
        <HiddenCapabilities {...props} />
      </FormGroup>
    </Box>
  )
}
