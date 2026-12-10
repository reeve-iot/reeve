import { FormControl, InputLabel, MenuItem, Select } from '@mui/material'
import { useQuery } from '@tanstack/react-query'
import type { PortValueEditorContext } from '@reeve-iot/workflow-mui'
import { typedDevicesQueryOptions } from '../../../devices/typedDevicesQuery'
import { fieldValueText } from './fieldValueText'
import { devicesOffered, isUnlistedDeviceId, unknownDeviceLabel } from '../../deviceSubtypes'

export function DeviceValueEditor({ fieldName, fieldType, label, rawValue, onChange }: PortValueEditorContext) {
  const devicesQuery = useQuery(typedDevicesQueryOptions)
  const stored = fieldValueText(rawValue) ?? ''
  const devices = devicesOffered(devicesQuery.data ?? [], fieldType, stored)
  const unlisted = devicesQuery.isSuccess && isUnlistedDeviceId(devicesQuery.data, stored)
  return (
    <FormControl fullWidth size="small" disabled={devicesQuery.isLoading}>
      <InputLabel>{label}</InputLabel>
      <Select
        label={label}
        value={devices.some((d) => d.id === stored) || unlisted ? stored : ''}
        data-testid={`port-value-input-${fieldName}`}
        onChange={(e) => { onChange(e.target.value) }}
      >
        {devices.map((d) => <MenuItem key={d.id} value={d.id}>{d.friendlyName}</MenuItem>)}
        {unlisted && <MenuItem value={stored}>{unknownDeviceLabel(stored)}</MenuItem>}
      </Select>
    </FormControl>
  )
}
