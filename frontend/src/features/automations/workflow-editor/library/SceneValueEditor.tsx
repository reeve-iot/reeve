import { FormControl, InputLabel, MenuItem, Select } from '@mui/material'
import { useQuery } from '@tanstack/react-query'
import type { PortValueEditorContext } from '@reeve-iot/workflow-mui'
import { fieldValueText } from './fieldValueText'
import { apiClient } from '../../../../lib/api'
import { queryKeys } from '../../../../lib/queryKeys'

export function SceneValueEditor({ fieldName, label, rawValue, onChange }: PortValueEditorContext) {
  const scenesQuery = useQuery({
    queryKey: queryKeys.scenes,
    queryFn: ({ signal }) => apiClient.scenes.list(signal),
    staleTime: 60_000,
  })
  return (
    <FormControl fullWidth size="small" disabled={scenesQuery.isLoading}>
      <InputLabel>{label}</InputLabel>
      <Select
        label={label}
        value={fieldValueText(rawValue) ?? ''}
        data-testid={`port-value-input-${fieldName}`}
        onChange={(e) => { onChange(e.target.value) }}
      >
        {(scenesQuery.data ?? []).map((s) => <MenuItem key={s.id} value={s.id}>{s.name}</MenuItem>)}
      </Select>
    </FormControl>
  )
}
