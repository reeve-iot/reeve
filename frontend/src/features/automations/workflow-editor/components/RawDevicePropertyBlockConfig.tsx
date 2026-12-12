import { FormControl, InputLabel, Select, MenuItem, TextField, FormHelperText, Typography, Box } from '@mui/material'
import { useMemo } from 'react'
import { useQuery } from '@tanstack/react-query'
import type { WorkflowNode } from '@reeve-iot/workflow-core'
import type { TypedDeviceSummary } from '../../../../contracts/typedDeviceContracts'
import { apiClient } from '../../../../lib/api'
import { queryKeys } from '../../../../lib/queryKeys'
import { RAW_DEVICE_PROPERTY_BLOCK_IDS } from './deviceCapabilityBlocks'

type NodeConfig = WorkflowNode['configuration']

interface RawDevicePropertyBlockConfigProps {
  blockTypeId: string
  configuration: NodeConfig
  device: TypedDeviceSummary | undefined
  onChange: (config: NodeConfig) => void
}

function propertyHelpText(state: {
  hasDevice: boolean
  isLoading: boolean
  isError: boolean
  propertyCount: number
  isSet: boolean
}): string {
  if (!state.hasDevice) return 'Select a device to choose a raw vendor property.'
  if (state.isLoading) return "Loading this device's raw vendor properties…"
  if (state.isError) return "Could not load this device's raw vendor properties."
  if (state.propertyCount === 0) {
    return state.isSet ? 'This device exposes no writable raw vendor properties.' : 'This device exposes no raw vendor properties.'
  }
  return 'A raw vendor property with no canonical capability.'
}

export function RawDevicePropertyBlockConfig({ blockTypeId, configuration, device, onChange }: RawDevicePropertyBlockConfigProps) {
  const isSet = blockTypeId === RAW_DEVICE_PROPERTY_BLOCK_IDS.set

  const deviceId = device?.id ?? ''
  const detailQuery = useQuery({
    queryKey: queryKeys.typedDevice(deviceId),
    queryFn: ({ signal }) => apiClient.devices.getTypedDevice(deviceId, signal),
    enabled: deviceId !== '',
  })

  const properties = useMemo(() => {
    const unmapped = detailQuery.data?.unmappedProperties ?? []
    return isSet ? unmapped.filter((p) => !p.isReadOnly) : unmapped
  }, [detailQuery.data, isSet])

  const selectedKey = typeof configuration.PropertyKey === 'string' ? configuration.PropertyKey : ''
  const selectedProperty = properties.find((p) => p.key === selectedKey)
  const unavailable = detailQuery.isLoading || detailQuery.isError

  return (
    <Box
      data-testid="raw-device-property-config"
      sx={{ p: 1.5, border: '1px dashed', borderColor: 'warning.main', borderRadius: 1, display: 'flex', flexDirection: 'column', gap: 2 }}
    >
      <Typography variant="caption" color="warningText" sx={{ fontWeight: 600 }}>
        Advanced: raw vendor property (no canonical capability)
      </Typography>

      <FormControl fullWidth size="small" disabled={unavailable} error={detailQuery.isError}>
        <InputLabel>Vendor property *</InputLabel>
        <Select
          label="Vendor property *"
          data-testid="raw-property-select"
          value={selectedKey}
          onChange={(e) => onChange({ ...configuration, PropertyKey: e.target.value, ...(isSet ? { Value: '' } : {}) })}
        >
          {properties.map((p) => (
            <MenuItem key={p.key} value={p.key}>
              {p.displayName || p.key}
            </MenuItem>
          ))}
          {selectedKey !== '' && selectedProperty == null && (
            <MenuItem key={selectedKey} value={selectedKey}>
              {selectedKey}
            </MenuItem>
          )}
        </Select>
        <FormHelperText>
          {propertyHelpText({ hasDevice: device != null, isLoading: detailQuery.isLoading, isError: detailQuery.isError, propertyCount: properties.length, isSet })}
        </FormHelperText>
      </FormControl>

      {isSet && (selectedProperty != null || (unavailable && selectedKey !== '')) && (
        <RawValueInput
          allowedValues={selectedProperty?.allowedValues ?? null}
          value={configuration.Value}
          disabled={unavailable}
          onChange={(value) => onChange({ ...configuration, Value: value })}
        />
      )}
    </Box>
  )
}

function RawValueInput({
  allowedValues,
  value,
  disabled = false,
  onChange,
}: {
  allowedValues: string[] | null
  value: NodeConfig[string] | undefined
  disabled?: boolean
  onChange: (value: string) => void
}) {
  if (allowedValues && allowedValues.length > 0) {
    return (
      <FormControl fullWidth size="small" disabled={disabled}>
        <InputLabel>Value *</InputLabel>
        <Select
          label="Value *"
          data-testid="raw-value-select"
          value={typeof value === 'string' ? value : ''}
          onChange={(e) => onChange(e.target.value)}
        >
          {allowedValues.map((v) => (
            <MenuItem key={v} value={v}>
              {v}
            </MenuItem>
          ))}
        </Select>
      </FormControl>
    )
  }

  return (
    <TextField
      fullWidth
      size="small"
      label="Value *"
      data-testid="raw-value-text"
      disabled={disabled}
      value={typeof value === 'string' ? value : ''}
      onChange={(e) => onChange(e.target.value)}
      helperText="Raw value, passed through to the device unchanged."
    />
  )
}
