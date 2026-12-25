import { useState } from 'react'
import Button from '@mui/material/Button'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'

const MASK = '***'
const REPLACES_SAVED_TEXT = 'The saved value is hidden. What you type here replaces all of it.'

export interface LargeTextFieldProps {
  label: string
  value: string
  onChange: (value: string) => void
  rows: number
  required?: boolean
  disabled?: boolean
  helperText?: string
  error?: boolean
  onBlur?: () => void
}

export function LargeTextField({ label, value, onChange, rows, required = false, disabled = false, helperText, error = false, onBlur }: LargeTextFieldProps) {
  const kept = value === MASK
  const [saved, setSaved] = useState(kept)
  if (kept && !saved) setSaved(true)

  return (
    <Stack spacing={1}>
      {kept ? (
        <Button size="small" disabled={disabled} onClick={() => onChange('')}>
          Clear stored secret
        </Button>
      ) : null}
      <TextField
        label={label}
        size="small"
        multiline
        rows={rows}
        value={kept ? '' : value}
        placeholder={kept ? '(unchanged)' : undefined}
        slotProps={kept ? { inputLabel: { shrink: true } } : undefined}
        disabled={disabled}
        onChange={(event) => onChange(event.target.value)}
        onBlur={onBlur}
        required={required && !kept}
        helperText={saved && !error ? [helperText, REPLACES_SAVED_TEXT].filter(Boolean).join(' ') : helperText}
        error={error}
        fullWidth
      />
    </Stack>
  )
}
