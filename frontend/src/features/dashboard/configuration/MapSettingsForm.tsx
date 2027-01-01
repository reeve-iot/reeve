import Box from '@mui/material/Box'
import TextField from '@mui/material/TextField'
import FormControlLabel from '@mui/material/FormControlLabel'
import Checkbox from '@mui/material/Checkbox'
import { DecimalField } from '../../../components/DecimalField'
import type { MapWidget } from '../types'
import type { SettingsFormProps } from '../definitions/widgetDefinition'

export function MapSettingsForm({ draft: d, onChange }: SettingsFormProps<MapWidget>) {
  const update = (updates: Partial<MapWidget>) => onChange({ ...d, ...updates })
  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
      <Box sx={{ display: 'flex', gap: 2 }}>
        <DecimalField
          label="Center latitude"
          required
          min={-90}
          max={90}
          value={d.centerLat}
          onChange={(value) => update({ centerLat: value ?? Number.NaN })}
          fullWidth
        />
        <DecimalField
          label="Center longitude"
          required
          min={-180}
          max={180}
          value={d.centerLng}
          onChange={(value) => update({ centerLng: value ?? Number.NaN })}
          fullWidth
        />
      </Box>
      <TextField
        label="Zoom level"
        type="number"
        value={d.zoom}
        onChange={(e) => update({ zoom: Number(e.target.value) })}
        fullWidth
        slotProps={{ htmlInput: { min: 0, max: 18, step: 1 } }}
      />
      <FormControlLabel
        control={
          <Checkbox
            checked={d.showLocations}
            onChange={(e) => update({ showLocations: e.target.checked })}
          />
        }
        label="Show user locations"
      />
      <FormControlLabel
        control={
          <Checkbox
            checked={d.showGeofences}
            onChange={(e) => update({ showGeofences: e.target.checked })}
          />
        }
        label="Show geofences"
      />
      <TextField
        label="Location history (hours)"
        type="number"
        value={d.historyHours}
        onChange={(e) => update({ historyHours: Math.max(0, Math.min(168, Number(e.target.value))) })}
        fullWidth
        slotProps={{ htmlInput: { min: 0, max: 168, step: 1 } }}
        helperText="0 = disabled, 1–168 hours"
      />
    </Box>
  )
}
