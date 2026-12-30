import { useState, type ReactNode } from 'react'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import FormControl from '@mui/material/FormControl'
import Grid from '@mui/material/Grid'
import MenuItem from '@mui/material/MenuItem'
import Paper from '@mui/material/Paper'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import type { TypedDeviceDetail } from '../../../contracts/typedDeviceContracts'
import { DeviceControlPanel } from '../DeviceControlPanel'
import { getCategoryName } from '../deviceCategory'
import { useSensorSilence } from '../useSensorSilence'
import { DeviceHistoryChart } from '../components/DeviceHistoryChart'
import { DEFAULT_HISTORY_RANGE_HOURS, HISTORY_RANGE_OPTIONS } from '../components/historyRanges'

export function TypedDeviceControls({ typed, glance }: { typed: TypedDeviceDetail; glance: ReactNode }) {
  const device = { ...typed, silent: useSensorSilence(typed) }

  const isTelemetryStale = device.freshness.trim().toLowerCase() !== 'fresh'
  const isReadOnlyDevice = device.isControllable === false

  return (
    <Stack spacing={3}>
      {isTelemetryStale ? (
        <Alert severity="warning" role="status">
          Freshness is {device.freshness}. Latest state should be treated as historical until the device reports again.
        </Alert>
      ) : null}

      <Grid container spacing={3}>
        <Grid size={{ xs: 12, lg: 8 }}>
          <Paper
            elevation={1}
            component="section"
            aria-label={`${getCategoryName(device.deviceType)} ${isReadOnlyDevice ? 'readings' : 'controls'}`}
            sx={{ p: 3, height: '100%' }}
          >
            {!device.effectiveAccess.canControl && (
              <Alert severity="info" sx={{ mb: 2 }}>
                <Typography variant="body2" sx={{ fontWeight: 600 }}>View only</Typography>
                <Typography variant="body2">This device is read-only for your account.</Typography>
              </Alert>
            )}

            <DeviceControlPanel
              device={device}
              showExtraInfo={true}
              hideUnmappedProperties
            />
          </Paper>
        </Grid>

        <Grid size={{ xs: 12, lg: 4 }}>{glance}</Grid>
      </Grid>
    </Stack>
  )
}

export function TypedDeviceSections({
  logicalId,
}: {
  logicalId: string
}) {
  const [timeRangeHours, setTimeRangeHours] = useState(DEFAULT_HISTORY_RANGE_HOURS)

  return (
    <Paper elevation={1} sx={{ p: 3 }}>
      <Box sx={{ mb: 2, display: 'flex', justifyContent: 'space-between', alignItems: 'flex-start' }}>
        <Typography variant="h6" component="h2" color="textPrimary" sx={{ fontWeight: 600 }}>
          History chart
        </Typography>
        <FormControl size="small" sx={{ minWidth: 120 }}>
          <Select
            inputProps={{ 'aria-label': 'History range' }}
            value={timeRangeHours}
            onChange={(e) => setTimeRangeHours(Number(e.target.value))}
          >
            {HISTORY_RANGE_OPTIONS.map((option) => (
              <MenuItem key={option.hours} value={option.hours}>
                {option.label}
              </MenuItem>
            ))}
          </Select>
        </FormControl>
      </Box>
      <DeviceHistoryChart deviceId={logicalId} timeRangeHours={timeRangeHours} />
    </Paper>
  )
}
