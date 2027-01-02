import { FormControl, InputLabel, MenuItem, Select } from '@mui/material'
import type { PortValueEditorContext } from '@reeve-iot/workflow-mui'
import { useDevices } from '../../../devices/deviceTable'
import { fieldValueText } from './fieldValueText'
import { devicesOffered, isUnlistedDeviceId, unknownDeviceLabel } from '../../deviceSubtypes'

export function DeviceValueEditor({ fieldName, fieldType, label, rawValue, onChange }: PortValueEditorContext) {
  const devicesQuery = useDevices()
  const stored = fieldValueText(rawValue) ?? ''
  const devices = devicesOffered(devicesQuery.data ?? [], fieldType, stored)
  const unlisted = devicesQuery.data !== undefined && isUnlistedDeviceId(devicesQuery.data, stored)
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
