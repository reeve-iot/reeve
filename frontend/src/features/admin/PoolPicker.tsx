import Box from '@mui/material/Box'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Typography from '@mui/material/Typography'
import { CHOOSE_POOL_TITLE, type PoolPlacement } from './usePoolPlacement'

export function PoolPicker({ placement, disabled }: { placement: PoolPlacement; disabled?: boolean }) {
  if (!placement.applies) return null
  if (placement.placedPoolId !== null) {
    return (
      <Box data-testid="pool-picker-readonly">
        <Typography variant="subtitle2" color="textSecondary">Pool</Typography>
        <Typography variant="body2">Runs in the pool {placement.placedPoolId}</Typography>
      </Box>
    )
  }
  return (
    <Box data-testid="pool-picker">
      <FormControl size="small" fullWidth disabled={disabled}>
        <InputLabel id="install-pool-label">Pool</InputLabel>
        <Select
          labelId="install-pool-label"
          label="Pool"
          value={placement.selectedPoolId}
          onChange={(e) => placement.choose(e.target.value)}
          title={placement.selectedPoolId === '' ? CHOOSE_POOL_TITLE : undefined}
        >
          {placement.pools.map((pool) => (
            <MenuItem key={pool.id} value={pool.id}>
              {pool.name} ({pool.id}){pool.isDefault ? ' - default' : ''}
            </MenuItem>
          ))}
        </Select>
      </FormControl>
      <Typography variant="caption" color="textSecondary">
        {placement.selectedPoolId === '' ? CHOOSE_POOL_TITLE : 'The pool this plugin type runs in.'}
      </Typography>
    </Box>
  )
}
