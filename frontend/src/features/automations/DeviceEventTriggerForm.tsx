import { useQuery } from '@tanstack/react-query'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { useEffect, useId, useMemo, useState } from 'react'
import { typedDevicesQueryOptions } from '../devices/typedDevicesQuery'
import { CapabilityKind, type CapabilityAvailability } from '../../contracts/capabilityAvailability'
import { getDeclaredCanonicalChannels } from '../devices/controls/capabilityRendering'
import { useStableEmit } from './useStableEmit'

const EVENT_TYPE_OPTIONS: ReadonlyArray<{ token: string; label: string }> = [
  { token: 'button.singleClick', label: 'Single click' },
  { token: 'button.doubleClick', label: 'Double click' },
  { token: 'button.tripleClick', label: 'Triple click' },
  { token: 'button.hold', label: 'Hold' },
  { token: 'button.release', label: 'Release' },
  { token: 'dial.rotated', label: 'Rotate' },
  { token: 'sceneController.scene', label: 'Scene' },
  { token: 'raw', label: 'Raw' },
]

const ANY_EVENT = 'any'

interface DeviceEventTriggerConfig {
  deviceId: string
  eventType?: string
  buttonIndexText: string
}

interface DeviceEventTriggerFormProps {
  configurationJson: string
  onChange: (json: string) => void
  disabled?: boolean
}

function parseConfig(configurationJson: string): DeviceEventTriggerConfig {
  try {
    const parsed = JSON.parse(configurationJson) as {
      deviceId?: string
      eventType?: string
      buttonIndex?: number | string
    }
    return {
      deviceId: parsed.deviceId ?? '',
      eventType: typeof parsed.eventType === 'string' && parsed.eventType.length > 0 ? parsed.eventType : undefined,
      buttonIndexText:
        parsed.buttonIndex !== undefined && parsed.buttonIndex !== null ? String(parsed.buttonIndex) : '',
    }
  } catch {
    return { deviceId: '', eventType: undefined, buttonIndexText: '' }
  }
}

export function DeviceEventTriggerForm({ configurationJson, onChange, disabled }: DeviceEventTriggerFormProps) {
  const emit = useStableEmit(onChange)
  const devicesQuery = useQuery(typedDevicesQueryOptions)

  const [config, setConfig] = useState<DeviceEventTriggerConfig>(() => parseConfig(configurationJson))

  const deviceLabelId = useId()
  const eventLabelId = useId()

  useEffect(() => {
    const emitted: Record<string, unknown> = { deviceId: config.deviceId }
    if (config.eventType) {
      emitted.eventType = config.eventType
    }
    const trimmedButton = config.buttonIndexText.trim()
    if (/^\d+$/.test(trimmedButton)) {
      emitted.buttonIndex = Number.parseInt(trimmedButton, 10)
    }
    emit(JSON.stringify(emitted))
  }, [config, emit])

  const sceneControllers = useMemo(() => {
    const devices = devicesQuery.data ?? []
    return devices.filter((d) => d.deviceType === 'SceneController')
  }, [devicesQuery.data])
  const selectedDevice = sceneControllers.find((device) => device.id === config.deviceId)
  const buttons = (selectedDevice?.availabilityDescriptor?.capabilities ?? [])
    .filter((capability): capability is Extract<CapabilityAvailability, { kind: typeof CapabilityKind.Channel }> =>
      capability.kind === CapabilityKind.Channel && capability.key === 'scenecontroller.channels',
    )
    .flatMap(getDeclaredCanonicalChannels)
    .sort((a, b) => a.index - b.index)

  return (
    <Stack spacing={2}>
      <Typography variant="caption" sx={{ fontWeight: 600 }} color="textSecondary">
        Trigger on a device event (button click, dial rotation, scene activation)
      </Typography>

      <FormControl fullWidth size="small" disabled={disabled || devicesQuery.isLoading}>
        <InputLabel id={deviceLabelId}>Device</InputLabel>
        <Select
          labelId={deviceLabelId}
          value={config.deviceId}
          label="Device"
          onChange={(e) => setConfig((prev) => ({ ...prev, deviceId: e.target.value, buttonIndexText: '' }))}
        >
          {sceneControllers.map((d) => (
            <MenuItem key={d.id} value={d.id}>
              {d.friendlyName}
            </MenuItem>
          ))}
        </Select>
      </FormControl>

      <FormControl fullWidth size="small" disabled={disabled || !config.deviceId}>
        <InputLabel id={eventLabelId}>Event type</InputLabel>
        <Select
          labelId={eventLabelId}
          value={config.eventType ?? ANY_EVENT}
          label="Event type"
          onChange={(e) =>
            setConfig((prev) => ({
              ...prev,
              eventType: e.target.value === ANY_EVENT ? undefined : e.target.value,
            }))
          }
        >
          <MenuItem value={ANY_EVENT}>Any event</MenuItem>
          {EVENT_TYPE_OPTIONS.map((option) => (
            <MenuItem key={option.token} value={option.token}>
              {option.label}
            </MenuItem>
          ))}
        </Select>
      </FormControl>

      {buttons.length > 0 ? (
        <FormControl fullWidth size="small" disabled={disabled || !config.deviceId}>
          <InputLabel id="device-event-button-label">Button (optional)</InputLabel>
          <Select
            labelId="device-event-button-label"
            value={config.buttonIndexText}
            label="Button (optional)"
            onChange={(e) => setConfig((prev) => ({ ...prev, buttonIndexText: e.target.value }))}
          >
            <MenuItem value="">Any button</MenuItem>
            {config.buttonIndexText !== '' && !buttons.some((button) => String(button.index) === config.buttonIndexText) ? (
              <MenuItem value={config.buttonIndexText}>Saved button index {config.buttonIndexText}</MenuItem>
            ) : null}
            {buttons.map((button) => (
              <MenuItem key={button.index} value={String(button.index)}>{button.label}</MenuItem>
            ))}
          </Select>
        </FormControl>
      ) : (
        <TextField
          fullWidth
          size="small"
          type="number"
          label="Button index (optional)"
          value={config.buttonIndexText}
          onChange={(e) => setConfig((prev) => ({ ...prev, buttonIndexText: e.target.value }))}
          disabled={disabled || !config.deviceId}
          helperText="Optional raw button index for multi-button remotes. Leave empty to match any button."
          slotProps={{ htmlInput: { min: 0, step: 1 } }}
        />
      )}

      {sceneControllers.length === 0 && !devicesQuery.isLoading ? (
        <Typography variant="caption" color="textSecondary">
          No scene-controller / button devices found. Pair a remote that emits events to use this trigger.
        </Typography>
      ) : null}
    </Stack>
  )
}
