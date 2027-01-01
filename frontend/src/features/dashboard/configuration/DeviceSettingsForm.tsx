import Box from '@mui/material/Box'
import FormControlLabel from '@mui/material/FormControlLabel'
import Checkbox from '@mui/material/Checkbox'
import FormGroup from '@mui/material/FormGroup'
import Typography from '@mui/material/Typography'
import { useQuery } from '@tanstack/react-query'
import { typedDevicesQueryOptions } from '../../devices/typedDevicesQuery'
import type { DeviceWidget } from '../types'
import type { SettingsFormProps } from '../definitions/widgetDefinition'

export function DeviceSettingsForm({ draft: d, onChange }: SettingsFormProps<DeviceWidget>) {
  const { data: devices } = useQuery(typedDevicesQueryOptions)
  const update = (updates: Partial<DeviceWidget>) => onChange({ ...d, ...updates })
  const deviceDetail = devices?.find((dev) => dev.id === d.deviceId)
  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
      <Typography variant="subtitle2">Capabilities to hide</Typography>
      <FormGroup>
        {deviceDetail?.capabilities?.map((cap) => (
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
        ))}
        {!deviceDetail?.capabilities?.length && (
          <Typography variant="caption" color="textSecondary">
            No capabilities found for this device.
          </Typography>
        )}
      </FormGroup>
    </Box>
  )
}
