import { useId } from 'react'
import FormControl from '@mui/material/FormControl'
import FormControlLabel from '@mui/material/FormControlLabel'
import FormHelperText from '@mui/material/FormHelperText'
import FormLabel from '@mui/material/FormLabel'
import MenuItem from '@mui/material/MenuItem'
import Radio from '@mui/material/Radio'
import RadioGroup from '@mui/material/RadioGroup'
import TextField from '@mui/material/TextField'
import { enumOptionLabel, type ParsedParameter } from './workloadParameters'

export interface EnumParameterFieldProps {
  param: ParsedParameter
  label: string
  value: string
  onChange: (value: string) => void
  helperText?: string
}

export function EnumParameterField({ param, label, value, onChange, helperText }: EnumParameterFieldProps) {
  const testId = `param-field-${param.name}`
  const instanceId = useId()
  const groupName = `${testId}-${instanceId}`
  const labelId = `${groupName}-label`
  const selected = param.enumValues.includes(value) ? value : ''

  if (param.enumWidget === 'radio') {
    return (
      <FormControl data-testid={testId} required={param.required}>
        <FormLabel id={labelId}>{label}</FormLabel>
        <RadioGroup
          aria-labelledby={labelId}
          name={groupName}
          value={selected}
          onChange={(event) => onChange(event.target.value)}
        >
          {param.enumValues.map((option) => (
            <FormControlLabel
              key={option}
              value={option}
              control={<Radio size="small" />}
              label={enumOptionLabel(param, option)}
              data-testid={`${testId}-option-${option}`}
            />
          ))}
        </RadioGroup>
        {helperText ? <FormHelperText>{helperText}</FormHelperText> : null}
      </FormControl>
    )
  }

  return (
    <TextField
      data-testid={testId}
      select
      label={label}
      size="small"
      value={selected}
      onChange={(event) => onChange(event.target.value)}
      required={param.required}
      helperText={helperText}
      fullWidth
    >
      {param.enumValues.map((option) => (
        <MenuItem key={option} value={option}>
          {enumOptionLabel(param, option)}
        </MenuItem>
      ))}
    </TextField>
  )
}
