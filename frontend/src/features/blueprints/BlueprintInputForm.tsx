import { useMemo } from 'react'
import { useQuery } from '@tanstack/react-query'
import Box from '@mui/material/Box'
import Checkbox from '@mui/material/Checkbox'
import FormControl from '@mui/material/FormControl'
import FormControlLabel from '@mui/material/FormControlLabel'
import FormHelperText from '@mui/material/FormHelperText'
import InputAdornment from '@mui/material/InputAdornment'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import {
  UNLISTED_CAPABILITY_NOTE,
  canonicalCapabilityChoices,
  isUnlistedCapabilityKey,
} from '../devices/controls/capabilityRendering'
import type {
  BlueprintInputDefinition,
  BlueprintInputValue,
  CapabilitySelector,
  DeviceSelector,
  NumberSelector,
  TimeRangeValue,
} from '../../contracts/blueprintContracts'
import { DecimalField } from '../../components/DecimalField'

export interface BlueprintInputFormProps {
  inputs: BlueprintInputDefinition[]
  values: Record<string, BlueprintInputValue>
  onChange: (next: Record<string, BlueprintInputValue>) => void
  errors?: Record<string, string>
  highlightInputs?: ReadonlySet<string>
}

const TIME_RE = /^\d{2}:\d{2}$/

export function BlueprintInputForm({
  inputs,
  values,
  onChange,
  errors,
  highlightInputs,
}: BlueprintInputFormProps) {
  function setValue(name: string, value: BlueprintInputValue) {
    onChange({ ...values, [name]: value })
  }

  return (
    <Stack spacing={2}>
      {inputs.map((input) => (
        <Box
          key={input.name}
          sx={{
            ...(highlightInputs?.has(input.name)
              ? { p: 1.5, border: 1, borderColor: 'warning.main', borderRadius: 1 }
              : {}),
          }}
        >
          <InputRenderer
            input={input}
            value={values[input.name]}
            allValues={values}
            onChange={(v) => setValue(input.name, v)}
            error={errors?.[input.name]}
          />
        </Box>
      ))}
    </Stack>
  )
}

interface RendererProps {
  input: BlueprintInputDefinition
  value: BlueprintInputValue | undefined
  allValues: Record<string, BlueprintInputValue>
  onChange: (next: BlueprintInputValue) => void
  error?: string
}

function InputRenderer({ input, value, allValues, onChange, error }: RendererProps) {
  switch (input.selector.type) {
    case 'device':
      return (
        <DevicePicker
          input={input}
          selector={input.selector}
          value={typeof value === 'string' ? value : ''}
          onChange={onChange}
          error={error}
        />
      )
    case 'capability':
      return (
        <CapabilityPicker
          input={input}
          selector={input.selector}
          allValues={allValues}
          value={typeof value === 'string' ? value : ''}
          onChange={onChange}
          error={error}
        />
      )
    case 'room':
      return (
        <RoomPicker
          input={input}
          value={typeof value === 'string' ? value : ''}
          onChange={onChange}
          error={error}
        />
      )
    case 'number':
      return (
        <NumberInput
          input={input}
          selector={input.selector}
          value={typeof value === 'number' ? value : null}
          onChange={onChange}
          error={error}
        />
      )
    case 'time_range':
      return (
        <TimeRangePicker
          input={input}
          value={
            value && typeof value === 'object' && 'start' in value
              ? value
              : { start: '', end: '' }
          }
          onChange={onChange}
          error={error}
        />
      )
    case 'boolean':
      return (
        <BooleanInput
          input={input}
          value={typeof value === 'boolean' ? value : Boolean(input.default ?? false)}
          onChange={onChange}
        />
      )
    default:
      return (
        <TextField
          disabled
          fullWidth
          label={input.label}
          helperText={`Unsupported selector type (${(input.selector as { type?: string }).type ?? 'unknown'})`}
        />
      )
  }
}

interface DevicePickerProps {
  input: BlueprintInputDefinition
  selector: DeviceSelector
  value: string
  onChange: (next: string) => void
  error?: string
}

function DevicePicker({ input, selector, value, onChange, error }: DevicePickerProps) {
  const devicesQuery = useQuery({
    queryKey: queryKeys.logicalDevices.list({ pageSize: 500 }),
    queryFn: () => apiClient.logicalDevices.list({ pageSize: 500 }),
  })

  const devices = useMemo(() => {
    const all = devicesQuery.data?.items ?? []
    return all.filter((d) => {
      if (selector.deviceType && d.deviceType !== selector.deviceType) return false
      if (selector.capability) {
        const caps = d.sources.flatMap((s) => s.capabilities.map((c) => c.capabilityKey))
        if (!caps.some((k) => k.toLowerCase() === selector.capability!.toLowerCase())) {
          return false
        }
      }
      return true
    })
  }, [devicesQuery.data, selector.capability, selector.deviceType])

  return (
    <FormControl fullWidth size="small" error={Boolean(error)}>
      <InputLabel id={`input-${input.name}-label`}>{input.label}</InputLabel>
      <Select
        labelId={`input-${input.name}-label`}
        label={input.label}
        value={value}
        onChange={(e) => onChange(e.target.value)}
      >
        <MenuItem value="">
          <em>Select a device</em>
        </MenuItem>
        {devices.map((d) => (
          <MenuItem key={d.id} value={d.id}>
            {d.friendlyName} <Typography component="span" variant="caption" color="textSecondary" sx={{ ml: 1 }}>({d.deviceType})</Typography>
          </MenuItem>
        ))}
      </Select>
      <FormHelperText>
        {error
          ?? input.description
          ?? (selector.deviceType || selector.capability
            ? `Filtered to ${[selector.deviceType, selector.capability].filter(Boolean).join(' / ')}`
            : ' ')}
      </FormHelperText>
    </FormControl>
  )
}

interface CapabilityPickerProps {
  input: BlueprintInputDefinition
  selector: CapabilitySelector
  allValues: Record<string, BlueprintInputValue>
  value: string
  onChange: (next: string) => void
  error?: string
}

function CapabilityPicker({ input, selector, allValues, value, onChange, error }: CapabilityPickerProps) {
  const chosenDeviceId = allValues[selector.deviceInputName]
  const deviceId = typeof chosenDeviceId === 'string' ? chosenDeviceId : ''

  const deviceQuery = useQuery({
    queryKey: queryKeys.typedDevice(deviceId),
    queryFn: ({ signal }) => apiClient.devices.getTypedDevice(deviceId, signal),
    enabled: deviceId !== '',
  })

  const capabilities = useMemo(() => {
    const device = deviceQuery.data
    if (!device) return []

    return canonicalCapabilityChoices(device.availabilityDescriptor?.capabilities ?? [], selector.capabilityKinds ?? undefined)
  }, [deviceQuery.data, selector.capabilityKinds])

  const disabled = deviceId === ''
  const unlisted = deviceQuery.data != null
    && isUnlistedCapabilityKey(value, capabilities, deviceQuery.data.availabilityDescriptor?.capabilities)

  return (
    <FormControl fullWidth size="small" disabled={disabled} error={Boolean(error)}>
      <InputLabel id={`input-${input.name}-label`}>{input.label}</InputLabel>
      <Select
        labelId={`input-${input.name}-label`}
        label={input.label}
        value={value}
        onChange={(e) => onChange(e.target.value)}
      >
        <MenuItem value="">
          <em>Select a capability</em>
        </MenuItem>
        {capabilities.map((c) => (
          <MenuItem key={c.key} value={c.key}>
            {c.label}
          </MenuItem>
        ))}
        {value !== '' && !capabilities.some((c) => c.key === value) && (
          <MenuItem key={value} value={value}>
            {value}
          </MenuItem>
        )}
      </Select>
      <FormHelperText>
        {error
          ?? (unlisted ? UNLISTED_CAPABILITY_NOTE : null)
          ?? input.description
          ?? (disabled ? `Pick "${selector.deviceInputName}" first` : value !== '' ? value : ' ')}
      </FormHelperText>
    </FormControl>
  )
}

interface RoomPickerProps {
  input: BlueprintInputDefinition
  value: string
  onChange: (next: string) => void
  error?: string
}

function RoomPicker({ input, value, onChange, error }: RoomPickerProps) {
  const roomsQuery = useQuery({
    queryKey: queryKeys.rooms,
    queryFn: ({ signal }) => apiClient.rooms.list(signal),
  })

  const rooms = roomsQuery.data ?? []

  return (
    <FormControl fullWidth size="small" error={Boolean(error)}>
      <InputLabel id={`input-${input.name}-label`}>{input.label}</InputLabel>
      <Select
        labelId={`input-${input.name}-label`}
        label={input.label}
        value={value}
        onChange={(e) => onChange(e.target.value)}
      >
        <MenuItem value="">
          <em>Select a room</em>
        </MenuItem>
        {rooms.map((r) => (
          <MenuItem key={r.id} value={r.id}>
            {r.name}
          </MenuItem>
        ))}
      </Select>
      <FormHelperText>{error ?? input.description ?? ' '}</FormHelperText>
    </FormControl>
  )
}

interface NumberInputProps {
  input: BlueprintInputDefinition
  selector: NumberSelector
  value: number | null
  onChange: (next: number | null) => void
  error?: string
}

function NumberInput({ input, selector, value, onChange, error }: NumberInputProps) {
  const localError = useMemo(() => {
    if (error) return error
    if (value === null) return undefined
    if (selector.min !== undefined && value < selector.min) {
      return `Must be ≥ ${selector.min}`
    }
    if (selector.max !== undefined && value > selector.max) {
      return `Must be ≤ ${selector.max}`
    }
    return undefined
  }, [error, value, selector.min, selector.max])

  return (
    <DecimalField
      fullWidth
      size="small"
      label={input.label}
      value={value}
      onChange={onChange}
      min={selector.min}
      max={selector.max}
      step={selector.step}
      error={Boolean(localError)}
      helperText={localError ?? input.description ?? ' '}
      slotProps={{
        input: selector.unit
          ? { endAdornment: <InputAdornment position="end">{selector.unit}</InputAdornment> }
          : undefined,
      }}
    />
  )
}

interface TimeRangePickerProps {
  input: BlueprintInputDefinition
  value: TimeRangeValue
  onChange: (next: TimeRangeValue) => void
  error?: string
}

function TimeRangePicker({ input, value, onChange, error }: TimeRangePickerProps) {
  const validStart = value.start === '' || TIME_RE.test(value.start)
  const validEnd = value.end === '' || TIME_RE.test(value.end)

  return (
    <Box>
      <Typography variant="caption" color="textSecondary">
        {input.label}
      </Typography>
      <Stack direction="row" spacing={2}>
        <TextField
          size="small"
          type="time"
          label="Start"
          value={value.start}
          onChange={(e) => onChange({ ...value, start: e.target.value })}
          error={!validStart}
          helperText={!validStart ? 'Use HH:mm' : ' '}
        />
        <TextField
          size="small"
          type="time"
          label="End"
          value={value.end}
          onChange={(e) => onChange({ ...value, end: e.target.value })}
          error={!validEnd}
          helperText={!validEnd ? 'Use HH:mm' : ' '}
        />
      </Stack>
      {error && (
        <FormHelperText error>{error}</FormHelperText>
      )}
      {!error && (
        <FormHelperText>
          {input.description
            ? `${input.description} — End time must be on or after start time.`
            : 'End time must be on or after start time.'}
        </FormHelperText>
      )}
    </Box>
  )
}

interface BooleanInputProps {
  input: BlueprintInputDefinition
  value: boolean
  onChange: (next: boolean) => void
}

function BooleanInput({ input, value, onChange }: BooleanInputProps) {
  return (
    <FormControlLabel
      control={
        <Checkbox
          checked={value}
          onChange={(e) => onChange(e.target.checked)}
        />
      }
      label={
        <Box>
          <Typography variant="body2">{input.label}</Typography>
          {input.description && (
            <Typography variant="caption" color="textSecondary">{input.description}</Typography>
          )}
        </Box>
      }
    />
  )
}
