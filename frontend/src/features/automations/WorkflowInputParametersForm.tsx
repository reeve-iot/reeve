import { useQuery } from '@tanstack/react-query'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import FormControl from '@mui/material/FormControl'
import FormHelperText from '@mui/material/FormHelperText'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Stack from '@mui/material/Stack'
import TextField from '@mui/material/TextField'
import Typography from '@mui/material/Typography'
import Switch from '@mui/material/Switch'
import FormControlLabel from '@mui/material/FormControlLabel'
import CircularProgress from '@mui/material/CircularProgress'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { useEffect, useState, useMemo, type Dispatch, type ReactNode, type SetStateAction } from 'react'
import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import type { WorkflowParameter } from './workflow-editor/types/workflow'
import { typedDevicesQueryOptions } from '../devices/typedDevicesQuery'
import { PropertyTargetPicker } from './PropertyTargetPicker'
import { channelAtomOfTerm, propertyArgumentOfTerm, readPropertyRef } from './propertyTargets'
import { devicesOfTerm, deviceTypeOfSubtypeTerm, isDeviceTerm, isNullableTerm, isUnlistedDeviceId, unknownDeviceLabel } from './deviceSubtypes'
import { useStableEmit } from './useStableEmit'
import { DecimalField } from '../../components/DecimalField'

interface WorkflowInputParametersFormProps {
  workflowId: string
  inputParametersJson: string | null
  onChange: (json: string) => void
  onParametersChange?: (parameters: WorkflowParameter[]) => void
  onLoadingChange?: (isLoading: boolean) => void
  disabled?: boolean
  removedDeviceIds?: ReadonlySet<string>
}

interface ParameterContext {
  values: Record<string, unknown>
  setValues: Dispatch<SetStateAction<Record<string, unknown>>>
  pendingDevices: Record<string, string>
  setPendingDevices: Dispatch<SetStateAction<Record<string, string>>>
  devices: TypedDeviceSummary[]
  devicesQuery: { isPending: boolean; isSuccess: boolean; isLoading: boolean }
  disabled: boolean | undefined
  removedDeviceIds: ReadonlySet<string> | undefined
  handleValueChange: (name: string, value: unknown) => void
  clearValue: (name: string) => void
}

function renderPropertyParameter(
  ctx: ParameterContext,
  param: WorkflowParameter,
  propertyArgument: NonNullable<ReturnType<typeof propertyArgumentOfTerm>>,
) {
  const { values, setValues, pendingDevices, setPendingDevices, devices, devicesQuery, disabled, removedDeviceIds, handleValueChange } = ctx
    const stored = values[param.name]
    const binding = readPropertyRef(stored)
    const pending = pendingDevices[param.name]
    const without = <V,>(record: Record<string, V>) => Object.fromEntries(Object.entries(record).filter(([name]) => name !== param.name))
    const forget = () => setPendingDevices(without)
    return (
      <Stack key={param.name} spacing={1}>
        {stored !== undefined && binding === null && (
          <Alert severity="warning" data-testid="property-parameter-unreadable">
            The stored binding is not a device and property pair. Pick a property to replace it.
          </Alert>
        )}
        <PropertyTargetPicker
          devices={devices}
          devicesLoading={devicesQuery.isPending}
          deviceId={pending ?? binding?.deviceId ?? ''}
          propertyKey={pending === undefined ? (binding?.key ?? '') : ''}
          argument={propertyArgument}
          channel={channelAtomOfTerm(param.type)}
          label={param.displayName}
          disabled={disabled}
          required={param.isRequired}
          testIdPrefix="property-parameter"
          deviceRemoved={binding !== null && removedDeviceIds?.has(binding.deviceId) === true && pending === undefined}
          onDeviceChange={(deviceId) => setPendingDevices((prev) => ({ ...prev, [param.name]: deviceId }))}
          onPropertyChange={(choice) => {
            handleValueChange(param.name, { deviceId: pending ?? binding?.deviceId ?? '', key: choice.key })
            forget()
          }}
          onClear={param.isRequired ? undefined : () => {
            forget()
            setValues(without)
          }}
        />
      </Stack>
    )
}

function renderDeviceParameter(ctx: ParameterContext, param: WorkflowParameter, value: unknown) {
  const { devices, devicesQuery, disabled, removedDeviceIds, handleValueChange } = ctx
    const subtype = deviceTypeOfSubtypeTerm(param.type)
    const foreign = subtype === null || typeof value !== 'string' ? undefined : devices.find((d) => d.id === value && d.deviceType !== subtype)
    const nullable = isNullableTerm(param.type)
    const unlisted = devicesQuery.isSuccess && isUnlistedDeviceId(devices, value)
    return (
      <FormControl key={param.name} fullWidth size="small" disabled={disabled || devicesQuery.isLoading} required={param.isRequired} error={foreign !== undefined}>
        <InputLabel id={`device-parameter-${param.name}`}>{param.displayName}</InputLabel>
        <Select
          labelId={`device-parameter-${param.name}`}
          value={value}
          label={param.displayName}
          onChange={(e) => handleValueChange(param.name, e.target.value === '' && nullable ? null : e.target.value)}
        >
          {nullable && <MenuItem value=""><em>None</em></MenuItem>}
          {devicesOfTerm(devices, param.type).map((d) => (
            <MenuItem key={d.id} value={d.id}>
              {d.friendlyName}
            </MenuItem>
          ))}
          {foreign !== undefined && <MenuItem key={foreign.id} value={foreign.id}>{foreign.friendlyName}</MenuItem>}
          {unlisted && (
            <MenuItem key={value as string} value={value as string}>
              {removedDeviceIds?.has(value as string) ? 'Removed device' : unknownDeviceLabel(value as string)}
            </MenuItem>
          )}
        </Select>
        {foreign !== undefined && (
          <FormHelperText data-testid="device-parameter-foreign">
            {`${foreign.friendlyName} has type ${foreign.deviceType}, but this parameter takes a ${param.type.replace(/\?$/, '')}. Pick another.`}
          </FormHelperText>
        )}
      </FormControl>
    )
}

function renderBooleanParameter(ctx: ParameterContext, param: WorkflowParameter, value: unknown, label: ReactNode) {
  const { values, disabled, handleValueChange, clearValue } = ctx
  if (!param.isRequired) {
    return (
      <FormControl key={param.name} fullWidth size="small" disabled={disabled}>
        <InputLabel id={`boolean-parameter-${param.name}`} shrink>{param.displayName}</InputLabel>
        <Select
          displayEmpty
          notched
          labelId={`boolean-parameter-${param.name}`}
          value={typeof values[param.name] === 'boolean' ? String(values[param.name]) : ''}
          label={param.displayName}
          onChange={(e) => (e.target.value === '' ? clearValue(param.name) : handleValueChange(param.name, e.target.value === 'true'))}
        >
          <MenuItem value=""><em>Not set</em></MenuItem>
          <MenuItem value="true">On</MenuItem>
          <MenuItem value="false">Off</MenuItem>
        </Select>
      </FormControl>
    )
  }
  return (
    <FormControlLabel
      key={param.name}
      control={
        <Switch
          checked={!!value}
          onChange={(e) => handleValueChange(param.name, e.target.checked)}
          disabled={disabled}
        />
      }
      label={label}
    />
  )
}

function renderJsonParameter(ctx: ParameterContext, param: WorkflowParameter, value: unknown, label: ReactNode) {
  const { disabled, handleValueChange, clearValue } = ctx
  return (
    <TextField
      key={param.name}
      fullWidth
      size="small"
      label={label}
      value={typeof value === 'object' ? JSON.stringify(value) : value}
      onChange={(e) => {
        if (e.target.value === '') return clearValue(param.name)
        try {
          const parsed = JSON.parse(e.target.value)
          handleValueChange(param.name, parsed)
        } catch {
          handleValueChange(param.name, e.target.value)
        }
      }}
      disabled={disabled}
      required={param.isRequired}
      placeholder="JSON value"
    />
  )
}

export function WorkflowInputParametersForm({
  workflowId,
  inputParametersJson,
  onChange,
  onParametersChange,
  onLoadingChange,
  disabled,
  removedDeviceIds,
}: WorkflowInputParametersFormProps) {
  const emit = useStableEmit(onChange)
  const workflowQuery = useQuery({
    queryKey: [...queryKeys.workflows, workflowId],
    queryFn: () => apiClient.workflows.get(workflowId),
    enabled: !!workflowId,
  })

  const devicesQuery = useQuery(typedDevicesQueryOptions)

  const scenesQuery = useQuery({
    queryKey: queryKeys.scenes,
    queryFn: ({ signal }) => apiClient.scenes.list(signal),
  })

  const parameters = useMemo((): WorkflowParameter[] => {
    if (!workflowQuery.data?.inputParametersJson) return []
    try {
      return JSON.parse(workflowQuery.data.inputParametersJson)
    } catch {
      return []
    }
  }, [workflowQuery.data])

  const [values, setValues] = useState<Record<string, unknown>>(() => {
    try {
      return inputParametersJson ? JSON.parse(inputParametersJson) as Record<string, unknown> : {}
    } catch {
      return {}
    }
  })

  const [pendingDevices, setPendingDevices] = useState<Record<string, string>>({})

  const emitted = useMemo(() => {
    const untouched = parameters.filter((param) => param.isRequired && param.type.toLowerCase() === 'boolean' && !(param.name in values))
    const present = Object.entries(values).filter(([, value]) => !(typeof value === 'number' && Number.isNaN(value)))
    return { ...Object.fromEntries(untouched.map((param) => [param.name, false])), ...Object.fromEntries(present) }
  }, [parameters, values])

  useEffect(() => {
    emit(JSON.stringify(emitted))
  }, [emitted, emit])

  const isLoading = workflowQuery.isLoading
  useEffect(() => {
    onLoadingChange?.(isLoading)
  }, [isLoading, onLoadingChange])

  useEffect(() => {
    onParametersChange?.(parameters)
  }, [parameters, onParametersChange])

  if (workflowQuery.isLoading) {
    return (
      <Box sx={{ display: 'flex', justifyContent: 'center', p: 2 }}>
        <CircularProgress size={24} />
      </Box>
    )
  }

  if (parameters.length === 0) {
    return null
  }

  const devices = devicesQuery.data ?? []
  const scenes = scenesQuery.data ?? []

  const handleValueChange = (name: string, value: unknown) => {
    setValues((prev) => ({ ...prev, [name]: value }))
  }

  const clearValue = (name: string) => {
    setValues((prev) => Object.fromEntries(Object.entries(prev).filter(([key]) => key !== name)))
  }

  const parameterContext: ParameterContext = {
    values,
    setValues,
    pendingDevices,
    setPendingDevices,
    devices,
    devicesQuery,
    disabled,
    removedDeviceIds,
    handleValueChange,
    clearValue,
  }

  const renderParameter = (param: WorkflowParameter) => {
    const value = values[param.name] ?? ''
    const label = (
      <Box sx={{ display: 'flex', alignItems: 'center', gap: 1 }}>
        {param.displayName}
        {param.isRequired && (
          <Typography variant="caption" color="errorText" sx={{ fontStyle: 'italic' }}>
            (required)
          </Typography>
        )}
      </Box>
    )

    const propertyArgument = propertyArgumentOfTerm(param.type)
    if (propertyArgument !== null) return renderPropertyParameter(parameterContext, param, propertyArgument)

    if (isDeviceTerm(param.type)) return renderDeviceParameter(parameterContext, param, value)

    switch (param.type.toLowerCase()) {
      case 'string':
        return (
          <TextField
            key={param.name}
            fullWidth
            size="small"
            label={label}
            value={value}
            onChange={(e) => (e.target.value === '' ? clearValue(param.name) : handleValueChange(param.name, e.target.value))}
            disabled={disabled}
            required={param.isRequired}
          />
        )
      case 'number':
        return (
          <DecimalField
            key={param.name}
            fullWidth
            size="small"
            label={label}
            value={value === '' ? null : typeof value === 'number' ? value : Number.NaN}
            onChange={(next) => (next === null ? clearValue(param.name) : handleValueChange(param.name, next))}
            disabled={disabled}
            required={param.isRequired}
          />
        )
      case 'int':
        return (
          <TextField
            key={param.name}
            fullWidth
            size="small"
            type="number"
            label={label}
            value={value}
            onChange={(e) => (e.target.value === '' ? clearValue(param.name) : handleValueChange(param.name, Number(e.target.value)))}
            disabled={disabled}
            required={param.isRequired}
          />
        )
      case 'boolean':
        return renderBooleanParameter(parameterContext, param, value, label)
      case 'datetime':
        return (
          <TextField
            key={param.name}
            fullWidth
            size="small"
            type="datetime-local"
            label={label}
            value={value}
            onChange={(e) => (e.target.value === '' ? clearValue(param.name) : handleValueChange(param.name, e.target.value))}
            disabled={disabled}
            required={param.isRequired}
            slotProps={{ inputLabel: { shrink: true } }}
          />
        )
      case 'scene':
        return (
          <FormControl key={param.name} fullWidth size="small" disabled={disabled || scenesQuery.isLoading} required={param.isRequired}>
            <InputLabel>{param.displayName} (Scene)</InputLabel>
            <Select
              value={value}
              label={`${param.displayName} (scene)`}
              onChange={(e) => handleValueChange(param.name, e.target.value)}
            >
              {scenes.map((s) => (
                <MenuItem key={s.id} value={s.id}>
                  {s.name}
                </MenuItem>
              ))}
            </Select>
          </FormControl>
        )
      default:
        return renderJsonParameter(parameterContext, param, value, label)
    }
  }

  return (
    <Box>
      <Typography variant="subtitle2" gutterBottom sx={{ fontWeight: 600 }} color="textSecondary">
        Workflow parameters
      </Typography>
      <Stack spacing={2} sx={{ mt: 1 }}>
        {parameters.map(renderParameter)}
      </Stack>
    </Box>
  )
}
