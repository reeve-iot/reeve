import Box from '@mui/material/Box'
import TextField from '@mui/material/TextField'
import type { ImageWidget } from '../types'
import type { SettingsFormProps } from '../definitions/widgetDefinition'

export function ImageSettingsForm({ draft: d, onChange }: SettingsFormProps<ImageWidget>) {
  const update = (updates: Partial<ImageWidget>) => onChange({ ...d, ...updates })
  return (
    <Box sx={{ mt: 1 }}>
      <TextField
        label="Image URL"
        value={d.url}
        onChange={(e) => update({ url: e.target.value })}
        fullWidth
      />
    </Box>
  )
}
