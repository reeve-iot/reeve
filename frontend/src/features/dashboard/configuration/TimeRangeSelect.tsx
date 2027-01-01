import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import Select from '@mui/material/Select'
import MenuItem from '@mui/material/MenuItem'
import { TIME_RANGE_LABELS, type TimeRangeHours } from '../types'

export function TimeRangeSelect({ value, onChange }: { value: TimeRangeHours; onChange: (value: TimeRangeHours) => void }) {
  return (
    <FormControl fullWidth size="small">
      <InputLabel>Time range</InputLabel>
      <Select
        value={value}
        label="Time range"
        onChange={(e) => onChange(Number(e.target.value) as TimeRangeHours)}
      >
        {(Object.entries(TIME_RANGE_LABELS) as [string, string][]).map(([hours, label]) => (
          <MenuItem key={hours} value={Number(hours)}>
            {label}
          </MenuItem>
        ))}
      </Select>
    </FormControl>
  )
}
