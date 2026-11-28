import { useQuery } from '@tanstack/react-query'
import { useEffect, useState } from 'react'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { useAuthStore } from '../auth/authStore'
import { useStableEmit } from './useStableEmit'

interface GeofenceTriggerConfig {
  geofenceId: string
  userId: string
  useExplicitUserId: boolean
}

interface GeofenceTriggerFormProps {
  configurationJson: string
  onChange: (json: string) => void
  disabled?: boolean
}

export function GeofenceTriggerForm({ configurationJson, onChange, disabled }: GeofenceTriggerFormProps) {
  const userId = useAuthStore((state) => state.user?.id ?? '')

  const geofencesQuery = useQuery({
    queryKey: queryKeys.geofences,
    queryFn: ({ signal }) => apiClient.geofences.list(signal),
  })

  const emit = useStableEmit(onChange)

  const [config, setConfig] = useState<GeofenceTriggerConfig>(() => {
    try {
      const parsed = JSON.parse(configurationJson) as { geofenceId?: string; userId?: string }
      return {
        geofenceId: parsed.geofenceId ?? '',
        userId: parsed.userId ?? '',
        useExplicitUserId: Boolean(parsed.userId),
      }
    } catch {
      return {
        geofenceId: '',
        userId: '',
        useExplicitUserId: false,
      }
    }
  })

  useEffect(() => {
    const payload: Record<string, string> = {}

    if (config.geofenceId.trim()) {
      payload.geofenceId = config.geofenceId.trim()
    }

    if (config.useExplicitUserId && config.userId.trim()) {
      payload.userId = config.userId.trim()
    }

    emit(JSON.stringify(payload))
  }, [config, emit])

  const geofences = geofencesQuery.data ?? []

  return (
    <Stack spacing={2}>
      <Typography variant="caption" sx={{ fontWeight: 600 }} color="textSecondary">
        Observe geofence transitions
      </Typography>

      <FormControl fullWidth size="small" disabled={disabled || geofencesQuery.isLoading}>
        <InputLabel>Geofence</InputLabel>
        <Select
          value={config.geofenceId}
          label="Geofence"
          onChange={(event) => setConfig((current) => ({ ...current, geofenceId: event.target.value }))}
        >
          <MenuItem value="">Any geofence</MenuItem>
          {geofences.map((geofence) => (
            <MenuItem key={geofence.id} value={geofence.id}>
              {geofence.name}
            </MenuItem>
          ))}
        </Select>
      </FormControl>

      <FormControl fullWidth size="small" disabled={disabled}>
        <InputLabel>Tracked user</InputLabel>
        <Select
          value={config.useExplicitUserId ? 'explicit' : 'owner'}
          label="Tracked user"
          onChange={(event) => {
            const useExplicitUserId = event.target.value === 'explicit'
            setConfig((current) => ({
              ...current,
              useExplicitUserId,
              userId: useExplicitUserId ? current.userId || userId : '',
            }))
          }}
        >
          <MenuItem value="owner">Automation owner</MenuItem>
          <MenuItem value="explicit">Explicit owner ID</MenuItem>
        </Select>
      </FormControl>

      {config.useExplicitUserId ? (
        <TextField
          fullWidth
          size="small"
          label="Owner user ID"
          value={config.userId}
          onChange={(event) => setConfig((current) => ({ ...current, userId: event.target.value }))}
          disabled={disabled}
          helperText="Must match the automation owner. Leaving the selector on 'Automation owner' omits this field."
        />
      ) : (
        <Typography variant="caption" color="textSecondary">
          This trigger defaults to the automation owner, matching the backend authorization rule.
        </Typography>
      )}
    </Stack>
  )
}
