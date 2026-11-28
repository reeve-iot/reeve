import ShowChartOutlinedIcon from '@mui/icons-material/ShowChartOutlined'
import Box from '@mui/material/Box'
import Card from '@mui/material/Card'
import CardContent from '@mui/material/CardContent'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Typography from '@mui/material/Typography'
import { useState } from 'react'

import type { TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import { DeviceHistoryChart } from '../components/DeviceHistoryChart'
import { DEFAULT_HISTORY_RANGE_HOURS, HISTORY_RANGE_OPTIONS } from '../components/historyRanges'

const CARD_TITLE = 'History'
const RANGE_LABEL = 'History range'

export interface BasicDeviceHistoryCardProps {
  device: TypedDeviceSummary
}

export function BasicDeviceHistoryCard({ device }: BasicDeviceHistoryCardProps) {
  const [rangeHours, setRangeHours] = useState(DEFAULT_HISTORY_RANGE_HOURS)

  return (
    <Card variant="outlined" data-testid="basic-history-card">
      <CardContent>
        <Box sx={{ display: 'flex', alignItems: 'center', gap: 1, mb: 1 }}>
          <ShowChartOutlinedIcon fontSize="small" color="action" data-testid="basic-history-icon" />
          <Typography variant="subtitle2" component="h3" sx={{ fontWeight: 600, flex: 1, minWidth: 0 }}>
            {CARD_TITLE}
          </Typography>
          <Select
            size="small"
            value={rangeHours}
            onChange={(event) => setRangeHours(Number(event.target.value))}
            inputProps={{ 'aria-label': RANGE_LABEL }}
            sx={{ minWidth: 132 }}
          >
            {HISTORY_RANGE_OPTIONS.map((option) => (
              <MenuItem key={option.hours} value={option.hours}>
                {option.label}
              </MenuItem>
            ))}
          </Select>
        </Box>
        <DeviceHistoryChart deviceId={device.id} timeRangeHours={rangeHours} surface="resident" />
      </CardContent>
    </Card>
  )
}
