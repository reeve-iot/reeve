import { useQuery } from '@tanstack/react-query'
import FormControl from '@mui/material/FormControl'
import FormHelperText from '@mui/material/FormHelperText'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { useEffect, useId, useMemo, useState } from 'react'
import { CAMERA_MOTION_EDGES, type CameraMotionEdge, validateCooldownSeconds } from './cameraTriggerConfig'
import { typedDevicesQueryOptions } from '../devices/typedDevicesQuery'
import { useStableEmit } from './useStableEmit'

interface CameraMotionConfig {
  deviceId: string
  edge: CameraMotionEdge
  cooldownSecondsText: string
}

interface CameraMotionTriggerFormProps {
  configurationJson: string
  onChange: (json: string) => void
  disabled?: boolean
}

const DEFAULT_EDGE: CameraMotionEdge = 'started'

function isEdge(value: unknown): value is CameraMotionEdge {
  return CAMERA_MOTION_EDGES.some((edge) => edge.value === value)
}

function normaliseEdge(value: unknown): CameraMotionEdge {
  const token = typeof value === 'string' ? value.trim().toLowerCase() : value
  return isEdge(token) ? token : DEFAULT_EDGE
}

function parseConfig(configurationJson: string): CameraMotionConfig {
  try {
    const parsed = JSON.parse(configurationJson) as {
      deviceId?: string
      edge?: string
      cooldownSeconds?: number | string
    }
    return {
      deviceId: parsed.deviceId ?? '',
      edge: normaliseEdge(parsed.edge),
      cooldownSecondsText:
        parsed.cooldownSeconds !== undefined && parsed.cooldownSeconds !== null
          ? String(parsed.cooldownSeconds)
          : '',
    }
  } catch {
    return { deviceId: '', edge: DEFAULT_EDGE, cooldownSecondsText: '' }
  }
}

export function CameraMotionTriggerForm({ configurationJson, onChange, disabled }: CameraMotionTriggerFormProps) {
  const devicesQuery = useQuery(typedDevicesQueryOptions)

  const [config, setConfig] = useState<CameraMotionConfig>(() => parseConfig(configurationJson))

  const deviceLabelId = useId()
  const edgeLabelId = useId()

  const cooldownError = validateCooldownSeconds(config.cooldownSecondsText)

  const emit = useStableEmit(onChange)

  useEffect(() => {
    const emitted: Record<string, unknown> = { deviceId: config.deviceId, edge: config.edge }

    const cooldown = config.cooldownSecondsText.trim()
    if (cooldown !== '') {
      emitted.cooldownSeconds = Number.isFinite(Number(cooldown)) ? Number(cooldown) : cooldown
    }

    emit(JSON.stringify(emitted))
  }, [config, emit])

  const cameras = useMemo(
    () => (devicesQuery.data ?? []).filter((d) => d.deviceType === 'Camera'),
    [devicesQuery.data],
  )

  return (
    <Stack spacing={2}>
      <Typography variant="caption" sx={{ fontWeight: 600 }} color="textSecondary">
        Trigger when a camera starts or stops seeing motion
      </Typography>

      <FormControl fullWidth size="small" required disabled={disabled || devicesQuery.isLoading}>
        <InputLabel id={deviceLabelId}>Camera</InputLabel>
        <Select
          labelId={deviceLabelId}
          value={config.deviceId}
          label="Camera"
          onChange={(e) => setConfig((prev) => ({ ...prev, deviceId: e.target.value }))}
        >
          {cameras.map((d) => (
            <MenuItem key={d.id} value={d.id}>
              {d.friendlyName}
            </MenuItem>
          ))}
        </Select>
      </FormControl>

      <FormControl fullWidth size="small" disabled={disabled || !config.deviceId}>
        <InputLabel id={edgeLabelId}>Fires when</InputLabel>
        <Select
          labelId={edgeLabelId}
          value={config.edge}
          label="Fires when"
          onChange={(e) => setConfig((prev) => ({ ...prev, edge: e.target.value as CameraMotionEdge }))}
        >
          {CAMERA_MOTION_EDGES.map((edge) => (
            <MenuItem key={edge.value} value={edge.value}>
              {edge.label}
            </MenuItem>
          ))}
        </Select>
        <FormHelperText>
          The stop comes a few seconds after the last movement. Pair a start and a stop by{' '}
          {'${trigger.stretchId}'}.
        </FormHelperText>
      </FormControl>

      <TextField
        fullWidth
        size="small"
        type="number"
        label="Minimum interval between fires (seconds)"
        value={config.cooldownSecondsText}
        onChange={(e) => setConfig((prev) => ({ ...prev, cooldownSecondsText: e.target.value }))}
        disabled={disabled || !config.deviceId}
        error={cooldownError !== null}
        helperText={
          cooldownError ??
          'Leave empty to fire on every stretch. Otherwise further fires on this camera are ignored for this long.'
        }
        slotProps={{ htmlInput: { min: 0, step: 1 } }}
      />

      {cameras.length === 0 && !devicesQuery.isLoading ? (
        <Typography variant="caption" color="textSecondary">
          No cameras found. Install a camera plugin and pair a camera to use this trigger.
        </Typography>
      ) : (
        <Typography variant="caption" color="textSecondary">
          Counts every source of the camera. Motion that starts during or just after a camera move waits for a
          pause of about 6 s; motion already visible before the move keeps counting.
        </Typography>
      )}
    </Stack>
  )
}
