import { useState } from 'react'
import Box from '@mui/material/Box'
import Button from '@mui/material/Button'
import Checkbox from '@mui/material/Checkbox'
import FormControlLabel from '@mui/material/FormControlLabel'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import type { ConfigFlowStep } from '../../../contracts/generated/configFlow'
import type { PluginConfigFieldResponse } from '../../../contracts/generated/plugins'
import { SecretField } from '../../secrets/SecretField'
import { PluginSelectField } from '../PluginSelectField'
import { configHostFieldErrors } from '../pluginConfigHosts'

interface FormStepRendererProps {
  step: ConfigFlowStep
  isPending: boolean
  onSubmit: (answers: Record<string, unknown>) => void
  onBack?: () => void
  onCancel: () => void
  editingExisting?: boolean
  hostTokens?: readonly string[]
}

function getInitialValues(fields: PluginConfigFieldResponse[]): Record<string, string> {
  const values: Record<string, string> = {}
  for (const field of fields) {
    values[field.name] = field.defaultValue ?? ''
  }
  return values
}

export function FormStepRenderer({ step, isPending, onSubmit, onBack, onCancel, editingExisting = false, hostTokens }: FormStepRendererProps) {
  const fields = step.fields ?? []
  const [values, setValues] = useState<Record<string, string>>(() => getInitialValues(fields))
  const [storedValuesAtMount] = useState(() => values)
  const [touched, setTouched] = useState<ReadonlySet<string>>(() => new Set())
  const [revealErrors, setRevealErrors] = useState(false)
  const hostErrors = configHostFieldErrors(
    hostTokens,
    Object.fromEntries(fields.filter((f) => f.type !== 'Boolean' && f.type !== 'Integer').map((f) => [f.name, values[f.name] ?? ''])),
  )

  function errorFor(name: string): string | undefined {
    return revealErrors || touched.has(name) ? hostErrors[name] : undefined
  }

  function markTouched(name: string) {
    if (touched.has(name)) return
    setTouched((prev) => new Set(prev).add(name))
  }

  function handleChange(fieldName: string, value: string) {
    setValues((prev) => ({ ...prev, [fieldName]: value }))
  }

  function handleSubmit(event: React.SubmitEvent) {
    event.preventDefault()
    if (Object.keys(hostErrors).length > 0) {
      setRevealErrors(true)
      return
    }
    const answers: Record<string, unknown> = {}
    for (const field of fields) {
      const raw = values[field.name] ?? ''
      if (field.type === 'Boolean') {
        answers[field.name] = raw === 'true'
      } else if (field.type === 'Integer') {
        answers[field.name] = raw === '' ? null : Number.parseInt(raw, 10)
      } else {
        answers[field.name] = raw
      }
    }
    onSubmit(answers)
  }

  return (
    <Box component="form" onSubmit={handleSubmit}>
      <Stack spacing={2}>
        {step.description ? (
          <Typography variant="body2">{step.description}</Typography>
        ) : null}

        {fields.length === 0 ? (
          <Typography variant="body2" color="textSecondary">No configuration fields for this step.</Typography>
        ) : null}

        {fields.map((field) => {
          const value = values[field.name] ?? ''
          const error = errorFor(field.name)

          if (field.type === 'Boolean') {
            return (
              <FormControlLabel
                key={field.name}
                control={
                  <Checkbox
                    checked={value === 'true'}
                    onChange={(event) => handleChange(field.name, event.target.checked ? 'true' : 'false')}
                  />
                }
                label={
                  <Box>
                    <Typography variant="body2">{field.label}</Typography>
                    {field.description ? (
                      <Typography variant="caption" color="textSecondary">{field.description}</Typography>
                    ) : null}
                  </Box>
                }
              />
            )
          }

          if (field.type === 'LargeText') {
            return (
              <TextField
                key={field.name}
                label={field.label + (field.required ? ' *' : '')}
                size="small"
                multiline
                rows={5}
                value={value}
                onChange={(event) => handleChange(field.name, event.target.value)}
                onBlur={() => markTouched(field.name)}
                required={field.required}
                helperText={error ?? field.description}
                error={Boolean(error)}
                fullWidth
              />
            )
          }

          if (field.type === 'Select') {
            return (
              <PluginSelectField
                key={field.name}
                field={field}
                value={value}
                disabled={isPending}
                onChange={(next) => handleChange(field.name, next)}
              />
            )
          }

          if (field.type === 'Password' || field.sensitive) {
            return (
              <SecretField
                key={field.name}
                label={field.label + (field.required ? ' *' : '')}
                value={value}
                onChange={(next) => handleChange(field.name, next)}
                required={field.required}
                disabled={isPending}
                pinVersion
                editing={editingExisting && Boolean(storedValuesAtMount[field.name])}
                maskSentinel="***"
                helperText={error ?? field.description ?? undefined}
                error={Boolean(error)}
                onBlur={() => markTouched(field.name)}
              />
            )
          }

          return (
            <TextField
              key={field.name}
              label={field.label + (field.required ? ' *' : '')}
              size="small"
              type={field.type === 'Integer' ? 'number' : 'text'}
              value={value}
              onChange={(event) => handleChange(field.name, event.target.value)}
              onBlur={() => markTouched(field.name)}
              required={field.required}
              helperText={error ?? field.description}
              error={Boolean(error)}
              fullWidth
            />
          )
        })}

        <Stack direction="row" spacing={1}>
          <Button type="submit" variant="contained" disabled={isPending}>
            {isPending ? 'Submitting...' : 'Next'}
          </Button>
          {onBack ? (
            <Button type="button" variant="outlined" onClick={onBack} disabled={isPending}>
              Back
            </Button>
          ) : null}
          <Button type="button" variant="outlined" onClick={onCancel} disabled={isPending}>
            Cancel
          </Button>
        </Stack>
      </Stack>
    </Box>
  )
}
