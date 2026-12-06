import Alert from '@mui/material/Alert'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { useQuery } from '@tanstack/react-query'
import { useEffect, useId, useState } from 'react'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { useStableEmit } from './useStableEmit'
import { useIsFeatureManaged } from '../auth/authStore'
import { featureKeys } from '../../contracts/featureKeys'

interface SunTriggerConfig {
  event: 'Sunrise' | 'Sunset'
  offsetMinutes: number
}

interface SunTriggerFormProps {
  configurationJson: string
  onChange: (json: string) => void
  disabled?: boolean
}

const WHOLE_MINUTES = /^-?\d+$/

function parseOffset(raw: unknown): number {
  if (typeof raw === 'number' && Number.isInteger(raw)) return raw
  if (typeof raw === 'string' && WHOLE_MINUTES.test(raw.trim())) return Number.parseInt(raw, 10)
  return 0
}

function parseConfig(configurationJson: string): SunTriggerConfig {
  try {
    const parsed = JSON.parse(configurationJson) as { event?: string; offsetMinutes?: unknown }
    const event =
      parsed.event === 'Sunrise' || parsed.event === 'Sunset' ? parsed.event : 'Sunrise'
    return { event, offsetMinutes: parseOffset(parsed.offsetMinutes) }
  } catch {
    return { event: 'Sunrise', offsetMinutes: 0 }
  }
}

export function SunTriggerForm({ configurationJson, onChange, disabled }: SunTriggerFormProps) {
  const emit = useStableEmit(onChange)
  const [config, setConfig] = useState<SunTriggerConfig>(() => parseConfig(configurationJson))
  const [offsetText, setOffsetText] = useState(() => String(parseConfig(configurationJson).offsetMinutes))
  const selectId = useId()
  const selectLabelId = `${selectId}-label`

  const homeManaged = useIsFeatureManaged(featureKeys.home)
  const homeQuery = useQuery({
    queryKey: queryKeys.home,
    queryFn: ({ signal }) => apiClient.home.get(signal),
  })
  const coordinatesUnset = homeQuery.data !== undefined
    && !(homeQuery.data.hasLocation ?? (homeQuery.data.latitude !== null && homeQuery.data.longitude !== null))

  useEffect(() => {
    emit(JSON.stringify({ event: config.event, offsetMinutes: config.offsetMinutes }))
  }, [config, emit])

  return (
    <Stack spacing={2}>
      <Typography variant="caption" sx={{ fontWeight: 600 }} color="textSecondary">
        Trigger on sunrise or sunset
      </Typography>

      <FormControl fullWidth size="small" disabled={disabled}>
        <InputLabel id={selectLabelId}>Sun event</InputLabel>
        <Select
          id={selectId}
          labelId={selectLabelId}
          value={config.event}
          label="Sun event"
          onChange={(e) =>
            setConfig((current) => ({
              ...current,
              event: e.target.value as 'Sunrise' | 'Sunset',
            }))
          }
        >
          <MenuItem value="Sunrise">Sunrise</MenuItem>
          <MenuItem value="Sunset">Sunset</MenuItem>
        </Select>
      </FormControl>

      <TextField
        fullWidth
        size="small"
        label="Offset (minutes)"
        type="number"
        value={offsetText}
        onChange={(e) => {
          const nextValue = e.target.value
          setOffsetText(nextValue)

          if (WHOLE_MINUTES.test(nextValue.trim())) {
            const parsed = Number.parseInt(nextValue, 10)
            setConfig((current) => ({
              ...current,
              offsetMinutes: parsed,
            }))
          }
        }}
        onBlur={() => {
          if (offsetText.trim() === '' || offsetText.trim() === '-') {
            setOffsetText('0')
            setConfig((current) => ({
              ...current,
              offsetMinutes: 0,
            }))
          }
        }}
        disabled={disabled}
        helperText="Positive or negative offset relative to the sun event."
        slotProps={{ htmlInput: { step: 1 } }}
      />

      {coordinatesUnset && (
        <Alert severity="warning">
          {homeManaged
            ? 'This trigger won\'t fire until your home\'s location is set. The location comes from the deployment configuration; ask whoever runs the deployment to declare it.'
            : 'This trigger won\'t fire until your home\'s location is set. Ask an administrator to set the home location under System → Home settings.'}
        </Alert>
      )}

      <Typography variant="caption" color="textSecondary">
        {homeManaged
          ? 'Sunrise and sunset times are computed from your home\'s coordinates (latitude / longitude), set by the deployment configuration.'
          : 'Sunrise and sunset times are computed from your home\'s coordinates (latitude / longitude), set under System → Home settings.'}
      </Typography>
    </Stack>
  )
}
