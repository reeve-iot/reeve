import { useQuery } from '@tanstack/react-query'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { useEffect, useId, useMemo, useState } from 'react'
import { validateCooldownSeconds, validateMinConfidence } from './cameraTriggerConfig'
import { typedDevicesQueryOptions } from '../devices/typedDevicesQuery'
import { useStableEmit } from './useStableEmit'
import { DecimalField } from '../../components/DecimalField'

interface CameraObjectDetectedConfig {
  deviceId: string
  objectClass: string
  zone: string
  minConfidence: number | null
  cooldownSecondsText: string
}

interface CameraObjectDetectedTriggerFormProps {
  configurationJson: string
  onChange: (json: string) => void
  disabled?: boolean
}

const EMPTY: CameraObjectDetectedConfig = {
  deviceId: '',
  objectClass: '',
  zone: '',
  minConfidence: null,
  cooldownSecondsText: '',
}

function parseConfig(configurationJson: string): CameraObjectDetectedConfig {
  try {
    const parsed = JSON.parse(configurationJson) as {
      deviceId?: string
      objectClass?: string
      zone?: string
      minConfidence?: number | string
      cooldownSeconds?: number | string
    }
    return {
      deviceId: parsed.deviceId ?? '',
      objectClass: parsed.objectClass ?? '',
      zone: parsed.zone ?? '',
      minConfidence:
        typeof parsed.minConfidence === 'number'
          ? parsed.minConfidence
          : parsed.minConfidence === undefined || parsed.minConfidence === null
            ? null
            : Number.NaN,
      cooldownSecondsText:
        parsed.cooldownSeconds !== undefined && parsed.cooldownSeconds !== null
          ? String(parsed.cooldownSeconds)
          : '',
    }
  } catch {
    return EMPTY
  }
}

export function CameraObjectDetectedTriggerForm({
  configurationJson,
  onChange,
  disabled,
}: CameraObjectDetectedTriggerFormProps) {
  const devicesQuery = useQuery(typedDevicesQueryOptions)

  const [config, setConfig] = useState<CameraObjectDetectedConfig>(() => parseConfig(configurationJson))

  const deviceLabelId = useId()

  const confidenceError = validateMinConfidence(config.minConfidence)
  const cooldownError = validateCooldownSeconds(config.cooldownSecondsText)

  const emit = useStableEmit(onChange)

  useEffect(() => {
    const emitted: Record<string, unknown> = { deviceId: config.deviceId }

    const objectClass = config.objectClass.trim()
    if (objectClass) emitted.objectClass = objectClass

    const zone = config.zone.trim()
    if (zone) emitted.zone = zone

    if (config.minConfidence !== null) emitted.minConfidence = config.minConfidence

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
        Trigger when a camera recognises something in frame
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
        label="Object class (optional)"
        value={config.objectClass}
        onChange={(e) => setConfig((prev) => ({ ...prev, objectClass: e.target.value }))}
        disabled={disabled || !config.deviceId}
        helperText="The detector's own label — e.g. person, car, dog. Leave empty to fire on anything it sees."
      />

      <TextField
        fullWidth
        size="small"
        label="Zone (optional)"
        value={config.zone}
        onChange={(e) => setConfig((prev) => ({ ...prev, zone: e.target.value }))}
        disabled={disabled || !config.deviceId}
        helperText="Matches the FIRST zone the camera reports for the object, ignoring case. A detection that arrives without a zone never matches a zone filter, so a camera with no zones configured fires nothing while this is set. Leave empty to fire in any zone."
      />

      <DecimalField
        fullWidth
        size="small"
        label="Minimum confidence (optional)"
        value={config.minConfidence}
        onChange={(value) => setConfig((prev) => ({ ...prev, minConfidence: value }))}
        min={0}
        max={1}
        disabled={disabled || !config.deviceId}
        error={confidenceError !== null}
        helperText={
          confidenceError ??
          "Between 0 and 1 \u2014 0.75 is 'only when the camera is at least 75% sure'. A detection that arrives without a confidence is not gated by the floor and still fires. Leave empty to accept any confidence."
        }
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
          'Leave empty to fire on every detection. Otherwise the same kind of object in the same zone on this camera is ignored for this long — a person and a car each get their own window. The interval is claimed for the whole cluster, so it survives a restart and a configuration edit.'
        }
        slotProps={{ htmlInput: { min: 0, step: 1 } }}
      />

      {cameras.length === 0 && !devicesQuery.isLoading ? (
        <Typography variant="caption" color="textSecondary">
          No cameras found. Install a camera plugin and pair a camera to use this trigger.
        </Typography>
      ) : (
        <Typography variant="caption" color="textSecondary">
          A camera whose plugin does not detect objects never fires this trigger — it degrades to silence
          rather than to an error.
        </Typography>
      )}
    </Stack>
  )
}
