import { useState } from 'react'
import Box from '@mui/material/Box'
import Checkbox from '@mui/material/Checkbox'
import FormControlLabel from '@mui/material/FormControlLabel'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import type { PluginConfigFieldResponse } from '../../contracts/generated/plugins'
import { SecretField } from '../secrets/SecretField'
import { PluginSelectField } from './PluginSelectField'
import { configHostFieldErrors, configHostModesByField } from './pluginConfigHosts'

export interface PluginConfigFieldsProps {
  fields: PluginConfigFieldResponse[]
  config: Record<string, string>
  onChange: (fieldName: string, value: string) => void
  disabled?: boolean
  isEditingExisting?: boolean
  pinVersion?: boolean
  hostTokens?: readonly string[]
  invalidFields?: readonly string[]
  revealErrors?: boolean
  secretReferences?: boolean
}

const SERVER_REFUSED_MESSAGE = 'This value is not valid.'

type NormalisedFieldKind = 'boolean' | 'password' | 'largetext' | 'integer' | 'select' | 'text'

function normaliseFieldType(type: string): NormalisedFieldKind {
  switch (type.trim().toLowerCase()) {
    case 'boolean':
    case 'bool':
      return 'boolean'
    case 'password':
    case 'secret':
      return 'password'
    case 'largetext':
    case 'large-text':
    case 'textarea':
      return 'largetext'
    case 'select':
      return 'select'
    case 'integer':
    case 'number':
    case 'int':
      return 'integer'
    default:
      return 'text'
  }
}

export function PluginConfigFields({
  fields,
  config,
  onChange,
  disabled = false,
  isEditingExisting = false,
  pinVersion = true,
  hostTokens,
  invalidFields,
  revealErrors = false,
  secretReferences = true,
}: PluginConfigFieldsProps) {
  const [touched, setTouched] = useState<ReadonlySet<string>>(() => new Set())
  const hostErrors = configHostFieldErrors(hostTokens, config)
  const hostFields = configHostModesByField(hostTokens)
  const serverInvalid = new Set((invalidFields ?? []).map((f) => f.toLowerCase()))

  function errorFor(name: string): string | undefined {
    const clientError = hostErrors[name]
    if (clientError && (revealErrors || touched.has(name))) return clientError
    if (serverInvalid.has(name.toLowerCase())) return clientError ?? SERVER_REFUSED_MESSAGE
    return undefined
  }

  function markTouched(name: string) {
    if (!hostFields.has(name.toLowerCase()) || touched.has(name)) return
    setTouched((prev) => new Set(prev).add(name))
  }

  return (
    <>
      {fields.map((field) => {
        const value = config[field.name] ?? ''
        const kind = normaliseFieldType(field.type)
        const error = errorFor(field.name)

        if (kind === 'boolean') {
          return (
            <FormControlLabel
              key={field.name}
              control={
                <Checkbox
                  checked={value === 'true'}
                  disabled={disabled}
                  onChange={(event) => onChange(field.name, event.target.checked ? 'true' : 'false')}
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

        if (kind === 'largetext') {
          return (
            <TextField
              key={field.name}
              label={field.label}
              size="small"
              multiline
              rows={6}
              value={value}
              disabled={disabled}
              onChange={(event) => onChange(field.name, event.target.value)}
              required={field.required}
              helperText={error ?? field.description}
              error={Boolean(error)}
              fullWidth
            />
          )
        }

        if (kind === 'select') {
          return (
            <PluginSelectField
              key={field.name}
              field={field}
              value={value}
              disabled={disabled}
              onChange={(next) => onChange(field.name, next)}
            />
          )
        }

        if (kind === 'password') {
          return (
            <SecretField
              key={field.name}
              label={field.label}
              value={value}
              disabled={disabled}
              onChange={(next) => onChange(field.name, next)}
              required={field.required && !isEditingExisting}
              editing={isEditingExisting}
              pinVersion={pinVersion}
              allowReferences={secretReferences}
              helperText={error ?? field.description ?? undefined}
              error={Boolean(error)}
              onBlur={() => markTouched(field.name)}
            />
          )
        }

        return (
          <TextField
            key={field.name}
            label={field.label}
            size="small"
            type={kind === 'integer' ? 'number' : 'text'}
            value={value}
            disabled={disabled}
            onChange={(event) => onChange(field.name, event.target.value)}
            onBlur={() => markTouched(field.name)}
            required={field.required}
            helperText={error ?? field.description}
            error={Boolean(error)}
            fullWidth
          />
        )
      })}
    </>
  )
}

