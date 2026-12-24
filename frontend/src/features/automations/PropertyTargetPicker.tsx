import { useId } from 'react'
import FormControl from '@mui/material/FormControl'
import FormHelperText from '@mui/material/FormHelperText'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { UNLISTED_CAPABILITY_NOTE } from '../devices/controls/capabilityRendering'
import { argumentInWords, propertyChoices, type ChannelAtom, type PropertyChoice } from './propertyTargets'

export interface PropertyTargetPickerProps {
  devices: readonly TypedDeviceSummary[]
  devicesLoading: boolean
  deviceId: string
  propertyKey: string
  argument: string | null
  channel?: ChannelAtom | null
  controllableOnly?: boolean
  label: string
  disabled?: boolean
  required?: boolean
  testIdPrefix: string
  onDeviceChange: (deviceId: string) => void
  onPropertyChange: (choice: PropertyChoice) => void
  onClear?: () => void
  deviceRemoved?: boolean
}

interface PickerHelpInputs {
  propertyKey: string
  devicesLoading: boolean
  deviceMissing: boolean
  deviceRemoved: boolean
  deviceFound: boolean
  declaresProperties: boolean
  unlisted: boolean
  hasChoices: boolean
  channel: ChannelAtom | null
  argument: string | null
}

function noChoicesHelp(channel: ChannelAtom | null, argument: string | null): string {
  if (channel !== null) return `This device has no ${channel.deviceType} channel.`
  return argument === null ? 'This device has no property a workflow can target.' : `This device has no property that holds ${argumentInWords(argument)}.`
}

function pickerHelp(inputs: PickerHelpInputs): string {
  if (inputs.devicesLoading) return 'Loading properties…'
  if (inputs.deviceMissing) {
    return inputs.deviceRemoved ? 'Removed device. Pick a current one.' : 'This device is not in the device list.'
  }
  if (inputs.deviceFound && !inputs.declaresProperties) return 'Reeve knows no properties of this device.'
  if (inputs.unlisted) return UNLISTED_CAPABILITY_NOTE
  if (inputs.deviceFound && !inputs.hasChoices) return noChoicesHelp(inputs.channel, inputs.argument)
  return inputs.propertyKey !== '' ? inputs.propertyKey : ' '
}

export function PropertyTargetPicker({
  devices, devicesLoading, deviceId, propertyKey, argument, channel = null, controllableOnly = false, label, disabled, required = false,
  testIdPrefix, onDeviceChange, onPropertyChange, onClear, deviceRemoved = false,
}: PropertyTargetPickerProps) {
  const id = useId()
  const device = devices.find((d) => d.id === deviceId)
  const descriptor = device?.availabilityDescriptor ?? null
  const choices = descriptor === null ? [] : propertyChoices(descriptor.capabilities, { argument, controllableOnly, channelPath: channel?.path ?? null })
  const offered = channel === null ? devices : devices.filter((d) => d.deviceType === channel.deviceType || d.id === deviceId)
  const deviceMissing = deviceId !== '' && !devicesLoading && device === undefined
  const unlisted = !devicesLoading && !deviceMissing && propertyKey !== '' && !choices.some((c) => c.key === propertyKey)

  const help = pickerHelp({
    propertyKey,
    devicesLoading,
    deviceMissing,
    deviceRemoved,
    deviceFound: device !== undefined,
    declaresProperties: descriptor !== null,
    unlisted,
    hasChoices: choices.length > 0,
    channel,
    argument,
  })

  return (
    <Stack direction={{ xs: 'column', sm: 'row' }} spacing={2}>
      <FormControl fullWidth size="small" disabled={disabled || devicesLoading} required={required}>
        <InputLabel id={`${id}-device`}>{`${label} (device)`}</InputLabel>
        <Select
          labelId={`${id}-device`}
          value={device === undefined && !devicesLoading ? '' : deviceId}
          label={`${label} (device)`}
          inputProps={{ 'data-testid': `${testIdPrefix}-device` }}
          onChange={(e) => {
            if (e.target.value === '') onClear?.()
            else onDeviceChange(e.target.value)
          }}
        >
          {onClear !== undefined && (
            <MenuItem value="">
              <em>None</em>
            </MenuItem>
          )}
          {offered.map((d) => (
            <MenuItem key={d.id} value={d.id}>
              {d.friendlyName}
            </MenuItem>
          ))}
          {devicesLoading && deviceId !== '' && <MenuItem value={deviceId}>{deviceId}</MenuItem>}
        </Select>
      </FormControl>
      <FormControl fullWidth size="small" disabled={disabled || deviceId === '' || devicesLoading || deviceMissing} required={required}>
        <InputLabel id={`${id}-property`}>{`${label} (property)`}</InputLabel>
        <Select
          labelId={`${id}-property`}
          value={propertyKey}
          label={`${label} (property)`}
          inputProps={{ 'data-testid': `${testIdPrefix}-key` }}
          onChange={(e) => {
            const choice = choices.find((c) => c.key === e.target.value)
            if (choice !== undefined) onPropertyChange(choice)
          }}
        >
          {choices.map((c) => (
            <MenuItem key={c.key} value={c.key}>
              {c.label}
            </MenuItem>
          ))}
          {propertyKey !== '' && !choices.some((c) => c.key === propertyKey) && (
            <MenuItem key={propertyKey} value={propertyKey}>
              {propertyKey}
            </MenuItem>
          )}
        </Select>
        <FormHelperText>{help}</FormHelperText>
      </FormControl>
    </Stack>
  )
}
