import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import type { SelectChangeEvent } from '@mui/material/Select'
import type { PluginListFilterValue } from './pluginListFilterUtils'

interface PluginListFilterProps {
  value: PluginListFilterValue
  onChange: (next: PluginListFilterValue) => void
}

export function PluginListFilter({ value, onChange }: PluginListFilterProps) {
  function handleChange(event: SelectChangeEvent<PluginListFilterValue>) {
    const next = event.target.value as PluginListFilterValue
    onChange(next)
  }

  return (
    <FormControl size="small" sx={{ minWidth: 180 }}>
      <InputLabel id="plugin-list-filter-label">Trust</InputLabel>
      <Select
        labelId="plugin-list-filter-label"
        label="Trust"
        value={value}
        onChange={handleChange}
        inputProps={{
          'aria-label': 'Filter plugins by verified status',
          'data-testid': 'plugin-list-filter-select',
        }}
      >
        <MenuItem value="all">All</MenuItem>
        <MenuItem value="verified">Verified only</MenuItem>
      </Select>
    </FormControl>
  )
}
