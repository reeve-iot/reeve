import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { useEffect, useId, useMemo, useState } from 'react'
import {
  PLATE_MATCH_MODES,
  type PlateMatchMode,
  parsePlateLines,
  validatePlateList,
} from './cameraTriggerConfig'
import { typedDevicesQueryOptions } from '../devices/typedDevicesQuery'
import { useStableEmit } from './useStableEmit'

interface CameraPlateRecognizedConfig {
  deviceId: string
  matchMode: PlateMatchMode
  platesText: string
}

interface CameraPlateRecognizedTriggerFormProps {
  configurationJson: string
  onChange: (json: string) => void
  disabled?: boolean
}

const DEFAULT_MATCH_MODE: PlateMatchMode = 'inList'

function isMatchMode(value: unknown): value is PlateMatchMode {
  return PLATE_MATCH_MODES.some((mode) => mode.value === value)
}

function parseConfig(configurationJson: string): CameraPlateRecognizedConfig {
  try {
    const parsed = JSON.parse(configurationJson) as {
      deviceId?: string
      matchMode?: string
      plates?: string
    }
    return {
      deviceId: parsed.deviceId ?? '',
      matchMode: isMatchMode(parsed.matchMode) ? parsed.matchMode : DEFAULT_MATCH_MODE,
      platesText: typeof parsed.plates === 'string' ? parsed.plates : '',
    }
  } catch {
    return { deviceId: '', matchMode: DEFAULT_MATCH_MODE, platesText: '' }
  }
}

export function CameraPlateRecognizedTriggerForm({
  configurationJson,
  onChange,
  disabled,
}: CameraPlateRecognizedTriggerFormProps) {
  const devicesQuery = useQuery(typedDevicesQueryOptions)

  const [config, setConfig] = useState<CameraPlateRecognizedConfig>(() => parseConfig(configurationJson))

  const deviceLabelId = useId()
  const matchModeLabelId = useId()

  const listError = validatePlateList(config.platesText, config.matchMode)
  const plateError = config.platesText.trim() === '' ? null : listError

  const emit = useStableEmit(onChange)

  useEffect(() => {
    const emitted: Record<string, unknown> = {
      deviceId: config.deviceId,
      matchMode: config.matchMode,
    }

    if (config.matchMode !== 'any' && validatePlateList(config.platesText, config.matchMode) === null) {
      const plates = parsePlateLines(config.platesText)
      if (plates.length > 0) {
        emitted.plates = plates.join('\n')
      }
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
        Trigger when a camera reads a registration plate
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
        <InputLabel id={matchModeLabelId}>Match mode</InputLabel>
        <Select
          labelId={matchModeLabelId}
          value={config.matchMode}
          label="Match mode"
          onChange={(e) =>
            setConfig((prev) => ({ ...prev, matchMode: e.target.value as PlateMatchMode }))
          }
        >
          {PLATE_MATCH_MODES.map((mode) => (
            <MenuItem key={mode.value} value={mode.value}>
              {mode.label}
            </MenuItem>
          ))}
        </Select>
      </FormControl>

      <TextField
        fullWidth
        multiline
        minRows={4}
        size="small"
        label="Watched plates (one per line)"
        value={config.platesText}
        onChange={(e) => setConfig((prev) => ({ ...prev, platesText: e.target.value }))}
        disabled={disabled || !config.deviceId || config.matchMode === 'any'}
        error={plateError !== null}
        helperText={
          plateError ??
          (config.matchMode === 'any'
            ? 'Not used in "Any plate" mode — the trigger fires on every plate, and this list is not saved.'
            : 'One registration number per line, and no names — this list holds plates and nothing else. Case, spaces and hyphens are ignored when matching.')
        }
      />

      <Alert severity="warning">
        Anything that can reach this camera&apos;s message broker can publish a plate, so treat a plate as
        a hint, not as a key: an automation that opens a gate opens it for whoever forged the number.
      </Alert>

      {cameras.length === 0 && !devicesQuery.isLoading ? (
        <Typography variant="caption" color="textSecondary">
          No cameras found. Install a camera plugin and pair a camera to use this trigger.
        </Typography>
      ) : (
        <Typography variant="caption" color="textSecondary">
          Plate recognition has to be enabled on the camera itself. A camera that does not read plates
          never fires this trigger.
        </Typography>
      )}
    </Stack>
  )
}
