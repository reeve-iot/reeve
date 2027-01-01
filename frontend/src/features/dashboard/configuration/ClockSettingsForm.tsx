import Box from '@mui/material/Box'
import TextField from '@mui/material/TextField'
import FormControl from '@mui/material/FormControl'
import FormControlLabel from '@mui/material/FormControlLabel'
import RadioGroup from '@mui/material/RadioGroup'
import Radio from '@mui/material/Radio'
import FormLabel from '@mui/material/FormLabel'
import { usableTimeZone } from '../../home/startGreeting'
import type { ClockWidget } from '../types'
import type { SettingsFormProps } from '../definitions/widgetDefinition'

export function ClockSettingsForm({ draft: d, onChange }: SettingsFormProps<ClockWidget>) {
  const update = (updates: Partial<ClockWidget>) => onChange({ ...d, ...updates })
  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
      <FormControl>
        <FormLabel>Clock format</FormLabel>
        <RadioGroup
          value={d.format}
          onChange={(e) => update({ format: e.target.value as ClockWidget['format'] })}
        >
          <FormControlLabel value="digital" control={<Radio />} label="Digital" />
          <FormControlLabel value="analog" control={<Radio />} label="Analog" />
        </RadioGroup>
      </FormControl>
      <TextField
        label="Timezone (IANA)"
        value={d.timezone || ''}
        onChange={(e) => update({ timezone: e.target.value || null })}
        placeholder="e.g. Europe/Prague, or empty for the home time zone"
        error={!!d.timezone?.trim() && usableTimeZone(d.timezone) === undefined}
        helperText={!!d.timezone?.trim() && usableTimeZone(d.timezone) === undefined
          ? 'Not a time zone this browser knows: the clock shows the home time zone instead.'
          : undefined}
        fullWidth
      />
    </Box>
  )
}
