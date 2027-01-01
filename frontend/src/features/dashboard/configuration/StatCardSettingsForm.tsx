import Box from '@mui/material/Box'
import TextField from '@mui/material/TextField'
import type { StatCardWidget } from '../types'
import type { SettingsFormProps } from '../definitions/widgetDefinition'

export function StatCardSettingsForm({ draft: d, onChange }: SettingsFormProps<StatCardWidget>) {
  const update = (updates: Partial<StatCardWidget>) => onChange({ ...d, ...updates })
  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
      <TextField
        label="Title"
        value={d.title}
        onChange={(e) => update({ title: e.target.value })}
        fullWidth
      />
      <TextField
        label="Value"
        value={d.value}
        onChange={(e) => update({ value: e.target.value })}
        fullWidth
      />
      <TextField
        label="Subtitle"
        value={d.subtitle}
        onChange={(e) => update({ subtitle: e.target.value })}
        fullWidth
      />
    </Box>
  )
}
