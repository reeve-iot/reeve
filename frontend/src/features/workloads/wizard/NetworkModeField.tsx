import FormControl from '@mui/material/FormControl'
import FormControlLabel from '@mui/material/FormControlLabel'
import FormHelperText from '@mui/material/FormHelperText'
import FormLabel from '@mui/material/FormLabel'
import Radio from '@mui/material/Radio'
import RadioGroup from '@mui/material/RadioGroup'
import type { WorkloadNetworkMode } from '../../../contracts/generated/workloads'
import { NETWORK_MODE_LABELS } from '../deployment/workloadParameters'

export interface NetworkModeFieldProps {
  name: string
  label: string
  options: readonly string[]
  value: string
  onChange: (value: string) => void
  helperText?: string
  required?: boolean
  testIdSuffix?: string
}

export function NetworkModeField({
  name,
  label,
  options,
  value,
  onChange,
  helperText,
  required,
  testIdSuffix,
}: NetworkModeFieldProps) {
  const testId = `param-field-${name}${testIdSuffix ? `-${testIdSuffix}` : ''}`

  return (
    <FormControl data-testid={testId} required={required}>
      <FormLabel id={`${testId}-label`}>{label}</FormLabel>
      <RadioGroup
        aria-labelledby={`${testId}-label`}
        name={testId}
        value={options.includes(value) ? value : ''}
        onChange={(event) => onChange(event.target.value)}
      >
        {options.map((option) => (
          <FormControlLabel
            key={option}
            value={option}
            control={<Radio size="small" />}
            label={NETWORK_MODE_LABELS[option as WorkloadNetworkMode] ?? option}
            data-testid={`${testId}-option-${option}`}
          />
        ))}
      </RadioGroup>
      {helperText ? <FormHelperText>{helperText}</FormHelperText> : null}
    </FormControl>
  )
}
