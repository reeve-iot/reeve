import { useQuery } from '@tanstack/react-query'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { useEffect, useId, useMemo, useState } from 'react'
import { validateCooldownSeconds } from './cameraTriggerConfig'
import { typedDevicesQueryOptions } from '../devices/typedDevicesQuery'
import { useStableEmit } from './useStableEmit'

interface CameraSoundDetectedConfig {
  deviceId: string
  soundClass: string
  cooldownSecondsText: string
}

interface CameraSoundDetectedTriggerFormProps {
  configurationJson: string
  onChange: (json: string) => void
  disabled?: boolean
}

const EMPTY: CameraSoundDetectedConfig = { deviceId: '', soundClass: '', cooldownSecondsText: '' }

function parseConfig(configurationJson: string): CameraSoundDetectedConfig {
  try {
    const parsed = JSON.parse(configurationJson) as {
      deviceId?: string
      soundClass?: string
      cooldownSeconds?: number | string
    }
    return {
      deviceId: parsed.deviceId ?? '',
      soundClass: parsed.soundClass ?? '',
      cooldownSecondsText:
        parsed.cooldownSeconds !== undefined && parsed.cooldownSeconds !== null
          ? String(parsed.cooldownSeconds)
          : '',
    }
  } catch {
    return EMPTY
  }
}

export function CameraSoundDetectedTriggerForm({
  configurationJson,
  onChange,
  disabled,
}: CameraSoundDetectedTriggerFormProps) {
  const devicesQuery = useQuery(typedDevicesQueryOptions)

  const [config, setConfig] = useState<CameraSoundDetectedConfig>(() => parseConfig(configurationJson))

  const deviceLabelId = useId()

  const cooldownError = validateCooldownSeconds(config.cooldownSecondsText)

  const emit = useStableEmit(onChange)

  useEffect(() => {
    const emitted: Record<string, unknown> = { deviceId: config.deviceId }

    const soundClass = config.soundClass.trim()
    if (soundClass) emitted.soundClass = soundClass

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
        Trigger when a camera hears a sound it can name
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

      <TextField
        fullWidth
        size="small"
        label="Sounds (optional)"
        value={config.soundClass}
        onChange={(e) => setConfig((prev) => ({ ...prev, soundClass: e.target.value }))}
        disabled={disabled || !config.deviceId}
        helperText="The camera's own names for the sounds — e.g. crying, bark, fire_alarm. Separate several with commas; case is ignored. Leave empty to fire on every sound the camera hears."
      />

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
          'Leave empty to fire on every report. Otherwise the same sound on this camera is ignored for this long — a bark and a cry each get their own window. The interval is claimed for the whole cluster, so it survives a restart and a configuration edit.'
        }
        slotProps={{ htmlInput: { min: 0, step: 1 } }}
      />

      {cameras.length === 0 && !devicesQuery.isLoading ? (
        <Typography variant="caption" color="textSecondary">
          No cameras found. Install a camera plugin and pair a camera to use this trigger.
        </Typography>
      ) : (
        <Typography variant="caption" color="textSecondary">
          A camera whose plugin does not classify audio never fires this trigger — it degrades to silence
          rather than to an error.
        </Typography>
      )}
    </Stack>
  )
}
