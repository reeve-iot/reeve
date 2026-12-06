import Box from '@mui/material/Box'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import Checkbox from '@mui/material/Checkbox'
import ListItemText from '@mui/material/ListItemText'
import { useEffect, useState, useMemo } from 'react'
import { useStableEmit } from './useStableEmit'

interface CronTriggerFormProps {
  configurationJson: string
  onChange: (json: string) => void
  disabled?: boolean
}

const DAYS_OF_WEEK = [
  { label: 'Mon', value: '1' },
  { label: 'Tue', value: '2' },
  { label: 'Wed', value: '3' },
  { label: 'Thu', value: '4' },
  { label: 'Fri', value: '5' },
  { label: 'Sat', value: '6' },
  { label: 'Sun', value: '0' },
]

export function CronTriggerForm({ configurationJson, onChange, disabled }: CronTriggerFormProps) {
  const emit = useStableEmit(onChange)
  const [mode, setMode] = useState<'daily' | 'weekly' | 'hourly'>(() => {
    try {
      const parsed = JSON.parse(configurationJson)
      const cron = parsed.cronExpression ?? ''
      if (cron === '0 * * * *') return 'hourly'
      if (cron.endsWith('* * *') && !cron.includes(',')) return 'daily'
      if (cron.split(' ').length === 5) return 'weekly'
      return 'daily'
    } catch {
      return 'daily'
    }
  })

  const [time, setTime] = useState(() => {
    try {
      const parsed = JSON.parse(configurationJson)
      const cron = parsed.cronExpression ?? '12:00'
      const parts = cron.split(' ')
      if (parts.length >= 2) {
        return `${parts[1].padStart(2, '0')}:${parts[0].padStart(2, '0')}`
      }
      return '12:00'
    } catch {
      return '12:00'
    }
  })

  const [days, setDays] = useState<string[]>(() => {
    try {
      const parsed = JSON.parse(configurationJson)
      const cron = parsed.cronExpression ?? ''
      const parts = cron.split(' ')
      if (parts.length === 5 && parts[4] !== '*') {
        return parts[4].split(',')
      }
      return ['1', '2', '3', '4', '5']
    } catch {
      return ['1', '2', '3', '4', '5']
    }
  })

  const cronExpression = useMemo(() => {
    if (mode === 'hourly') {
      return '0 * * * *'
    } else if (mode === 'daily') {
      const [hour, minute] = time.split(':')
      return `${Number.parseInt(minute)} ${Number.parseInt(hour)} * * *`
    } else if (mode === 'weekly') {
      const [hour, minute] = time.split(':')
      const daysStr = days.length > 0 ? days.join(',') : '*'
      return `${Number.parseInt(minute)} ${Number.parseInt(hour)} * * ${daysStr}`
    }
    return '0 * * * *'
  }, [mode, time, days])

  useEffect(() => {
    emit(JSON.stringify({ cronExpression }))
  }, [cronExpression, emit])

  return (
    <Stack spacing={2}>
      <Typography variant="caption" sx={{ fontWeight: 600 }} color="textSecondary">
        Schedule automation run
      </Typography>

      <FormControl fullWidth size="small" disabled={disabled}>
        <InputLabel>Frequency</InputLabel>
        <Select
          value={mode}
          label="Frequency"
          onChange={(e) => setMode(e.target.value as 'daily' | 'weekly' | 'hourly')}
        >
          <MenuItem value="hourly">Hourly</MenuItem>
          <MenuItem value="daily">Daily</MenuItem>
          <MenuItem value="weekly">Weekly</MenuItem>
        </Select>
      </FormControl>

      {(mode === 'daily' || mode === 'weekly') && (
        <TextField
          fullWidth
          size="small"
          label="Time"
          type="time"
          value={time}
          onChange={(e) => setTime(e.target.value)}
          disabled={disabled}
          slotProps={{ inputLabel: { shrink: true } }}
          helperText="Time is interpreted in the home's configured timezone (set under System → Home settings)."
        />
      )}

      {mode === 'weekly' && (
        <FormControl fullWidth size="small" disabled={disabled}>
          <InputLabel>Days of week</InputLabel>
          <Select
            multiple
            value={days}
            label="Days of week"
            onChange={(e) => setDays(typeof e.target.value === 'string' ? e.target.value.split(',') : e.target.value)}
            renderValue={(selected) => selected.map(s => DAYS_OF_WEEK.find(d => d.value === s)?.label).join(', ')}
          >
            {DAYS_OF_WEEK.map((day) => (
              <MenuItem key={day.value} value={day.value}>
                <Checkbox checked={days.indexOf(day.value) > -1} />
                <ListItemText primary={day.label} />
              </MenuItem>
            ))}
          </Select>
        </FormControl>
      )}

      <Box sx={{ mt: 1, p: 1, bgcolor: 'action.hover', borderRadius: 1 }}>
        <Typography variant="caption" color="textSecondary">
          Generated cron: <strong>{cronExpression}</strong>
        </Typography>
      </Box>
    </Stack>
  )
}
