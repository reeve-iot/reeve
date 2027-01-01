import Box from '@mui/material/Box'
import TextField from '@mui/material/TextField'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import Select from '@mui/material/Select'
import MenuItem from '@mui/material/MenuItem'
import type { TextWidget } from '../types'
import type { SettingsFormProps } from '../definitions/widgetDefinition'

export function TextSettingsForm({ draft: d, onChange }: SettingsFormProps<TextWidget>) {
  const update = (updates: Partial<TextWidget>) => onChange({ ...d, ...updates })
  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
      <TextField
        label="Content"
        multiline
        rows={4}
        value={d.content}
        onChange={(e) => update({ content: e.target.value })}
        fullWidth
      />
      <FormControl fullWidth>
        <InputLabel>Font size</InputLabel>
        <Select
          value={d.fontSize}
          label="Font size"
          onChange={(e) => update({ fontSize: e.target.value as TextWidget['fontSize'] })}
        >
          <MenuItem value="small">Small</MenuItem>
          <MenuItem value="medium">Medium</MenuItem>
          <MenuItem value="large">Large</MenuItem>
        </Select>
      </FormControl>
      <FormControl fullWidth>
        <InputLabel>Font style</InputLabel>
        <Select
          value={d.fontStyle}
          label="Font style"
          onChange={(e) => update({ fontStyle: e.target.value as TextWidget['fontStyle'] })}
        >
          <MenuItem value="normal">Normal</MenuItem>
          <MenuItem value="bold">Bold</MenuItem>
          <MenuItem value="italic">Italic</MenuItem>
        </Select>
      </FormControl>
    </Box>
  )
}
