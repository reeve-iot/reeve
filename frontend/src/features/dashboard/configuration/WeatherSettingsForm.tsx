import Box from '@mui/material/Box'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import Select from '@mui/material/Select'
import MenuItem from '@mui/material/MenuItem'
import { DecimalField } from '../../../components/DecimalField'
import type { WeatherWidget } from '../types'
import type { SettingsFormProps } from '../definitions/widgetDefinition'

export function WeatherSettingsForm({ draft: d, onChange }: SettingsFormProps<WeatherWidget>) {
  const update = (updates: Partial<WeatherWidget>) => onChange({ ...d, ...updates })
  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
      <Box sx={{ display: 'flex', gap: 2 }}>
        <DecimalField
          label="Latitude"
          required
          min={-90}
          max={90}
          value={d.latitude}
          onChange={(value) => update({ latitude: value ?? Number.NaN })}
          fullWidth
        />
        <DecimalField
          label="Longitude"
          required
          min={-180}
          max={180}
          value={d.longitude}
          onChange={(value) => update({ longitude: value ?? Number.NaN })}
          fullWidth
        />
      </Box>
      <FormControl fullWidth>
        <InputLabel>Units</InputLabel>
        <Select
          value={d.units}
          label="Units"
          onChange={(e) => update({ units: e.target.value as WeatherWidget['units'] })}
        >
          <MenuItem value="metric">Metric (°C, m/s)</MenuItem>
          <MenuItem value="imperial">Imperial (°F, mph)</MenuItem>
        </Select>
      </FormControl>
    </Box>
  )
}
