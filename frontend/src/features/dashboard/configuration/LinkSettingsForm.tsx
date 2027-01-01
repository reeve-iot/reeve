import Box from '@mui/material/Box'
import TextField from '@mui/material/TextField'
import FormControlLabel from '@mui/material/FormControlLabel'
import Checkbox from '@mui/material/Checkbox'
import type { LinkWidget } from '../types'
import type { SettingsFormProps } from '../definitions/widgetDefinition'

export function LinkSettingsForm({ draft: d, onChange }: SettingsFormProps<LinkWidget>) {
  const update = (updates: Partial<LinkWidget>) => onChange({ ...d, ...updates })
  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
      <TextField
        label="URL / path"
        value={d.href}
        onChange={(e) => update({ href: e.target.value })}
        fullWidth
      />
      <FormControlLabel
        control={
          <Checkbox
            checked={d.external}
            onChange={(e) => update({ external: e.target.checked })}
          />
        }
        label="Open in new tab (external)"
      />
    </Box>
  )
}
