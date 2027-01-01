import Box from '@mui/material/Box'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import Select from '@mui/material/Select'
import MenuItem from '@mui/material/MenuItem'
import Typography from '@mui/material/Typography'
import Alert from '@mui/material/Alert'
import { useQuery } from '@tanstack/react-query'
import { queryKeys } from '../../../lib/queryKeys'
import { apiClient } from '../../../lib/api'
import { helperQueryOptions } from '../../helpers/helperRealtime'
import type { HelperBooleanWidget, HelperCounterWidget, HelperNumberWidget } from '../types'
import type { SettingsFormProps } from '../definitions/widgetDefinition'

type HelperWidget = HelperBooleanWidget | HelperNumberWidget | HelperCounterWidget

interface HelperFieldsProps {
  draft: HelperWidget
  wantedType: 'Boolean' | 'Number' | 'Counter'
  update: (updates: { helperId: string; label?: string }) => void
}

function HelperFields({ draft: d, wantedType, update }: HelperFieldsProps) {
  const { data: helpers } = useQuery({
    queryKey: queryKeys.helpers(null),
    ...helperQueryOptions,
    queryFn: ({ signal }) => apiClient.helpers.list(null, signal),
  })
  const filtered = (helpers ?? []).filter((helper) => helper.type === wantedType)
  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 2, mt: 1 }}>
      <FormControl fullWidth>
        <InputLabel>{wantedType} helper</InputLabel>
        <Select
          value={d.helperId}
          label={`${wantedType} helper`}
          onChange={(e) => {
            const nextHelper = filtered.find((h) => h.id === e.target.value)
            const prevHelper = filtered.find((h) => h.id === d.helperId)
            const labelIsDefault = !d.label || d.label === prevHelper?.displayName
            update({
              helperId: e.target.value,
              ...(labelIsDefault && nextHelper ? { label: nextHelper.displayName } : {}),
            })
          }}
        >
          {filtered.map((helper) => (
            <MenuItem key={helper.id} value={helper.id}>
              {helper.displayName} <Typography component="span" variant="caption" sx={{ ml: 0.5 }} color="textSecondary">({helper.name})</Typography>
            </MenuItem>
          ))}
        </Select>
      </FormControl>
      {filtered.length === 0 ? (
        <Alert severity="info">
          No {wantedType} helpers yet. Create one from the Helpers page first.
        </Alert>
      ) : null}
    </Box>
  )
}

export function HelperBooleanSettingsForm({ draft, onChange }: SettingsFormProps<HelperBooleanWidget>) {
  return <HelperFields draft={draft} wantedType="Boolean" update={(updates) => onChange({ ...draft, ...updates })} />
}

export function HelperNumberSettingsForm({ draft, onChange }: SettingsFormProps<HelperNumberWidget>) {
  return <HelperFields draft={draft} wantedType="Number" update={(updates) => onChange({ ...draft, ...updates })} />
}

export function HelperCounterSettingsForm({ draft, onChange }: SettingsFormProps<HelperCounterWidget>) {
  return <HelperFields draft={draft} wantedType="Counter" update={(updates) => onChange({ ...draft, ...updates })} />
}
