import MenuItem from '@mui/material/MenuItem'
import TextField from '@mui/material/TextField'
import type { PluginConfigFieldResponse } from '../../contracts/generated/plugins'

interface PluginSelectFieldProps {
  field: PluginConfigFieldResponse
  value: string
  onChange: (value: string) => void
  disabled?: boolean
}

export function PluginSelectField({ field, value, onChange, disabled = false }: PluginSelectFieldProps) {
  const options = field.options ?? []
  const known = options.some((option) => option.value === value)
  return (
    <TextField
      id={`plugin-field-${field.name}`}
      select
      label={field.label + (field.required ? ' *' : '')}
      size="small"
      value={value}
      disabled={disabled}
      onChange={(event) => onChange(event.target.value)}
      required={field.required}
      helperText={field.description}
      fullWidth
    >
      {field.required ? null : (
        <MenuItem value="">
          <em>None</em>
        </MenuItem>
      )}
      {value !== '' && !known ? <MenuItem value={value}>{value}</MenuItem> : null}
      {options.map((option, index) => (
        <MenuItem key={`${index}:${option.value}`} value={option.value}>
          {option.label}
        </MenuItem>
      ))}
    </TextField>
  )
}
