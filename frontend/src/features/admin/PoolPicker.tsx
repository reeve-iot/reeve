import Box from '@mui/material/Box'
import FormControl from '@mui/material/FormControl'
import InputLabel from '@mui/material/InputLabel'
import MenuItem from '@mui/material/MenuItem'
import Select from '@mui/material/Select'
import Typography from '@mui/material/Typography'
import type { PluginPoolResponse } from '../../contracts/generated/plugins'
import { PythonRefusalNotice } from './PythonRefusalNotice'
import { type PoolPlacement } from './usePoolPlacement'

function poolLabel(pool: PluginPoolResponse): string {
  return `${pool.name} (${pool.id})${pool.isDefault ? ' - default' : ''}`
}

function PoolPython({ text, unfitReason }: { text: string | null | undefined; unfitReason: string | undefined }) {
  return (
    <>
      {text && <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>{text}</Typography>}
      {unfitReason && (
        <Typography variant="caption" color="warningText" sx={{ display: 'block' }}>{unfitReason}</Typography>
      )}
    </>
  )
}

export function PoolPicker({ placement, disabled }: { placement: PoolPlacement; disabled?: boolean }) {
  if (!placement.applies) return null
  if (placement.placedPoolId === null && !placement.needsChoice) return null
  const { python } = placement
  const needs = python && (
    <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
      This version runs on {python.needed}.
    </Typography>
  )
  const refusal = python?.refusal && <PythonRefusalNotice refusal={python.refusal} sx={{ mt: 1 }} />
  if (placement.placedPoolId !== null) {
    const placedPython = python && placement.pools.find((pool) => pool.id === placement.placedPoolId)?.python
    return (
      <Box data-testid="pool-picker-readonly">
        <Typography variant="subtitle2" color="textSecondary">Pool</Typography>
        <Typography variant="body2">Runs in the pool {placement.placedPoolId}{placedPython ? ` - ${placedPython}` : ''}</Typography>
        {needs}
        {refusal}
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
          title={placement.blockedTitle}
          MenuProps={python ? { slotProps: { paper: { sx: { maxWidth: 'min(552px, calc(100% - 32px))' } } } } : undefined}
          renderValue={python ? (id) => placement.pools.filter((pool) => pool.id === id).map(poolLabel).join('') : undefined}
        >
          {placement.pools.map((pool) => {
            const unfitReason = placement.unfitReasonOf(pool.id)
            return python ? (
              <MenuItem
                key={pool.id}
                value={pool.id}
                disabled={unfitReason !== undefined}
                sx={{ whiteSpace: 'normal', '&.Mui-disabled': { opacity: 1 } }}
              >
                <Box sx={{ minWidth: 0 }}>
                  <Typography color={unfitReason ? 'textDisabled' : undefined}>{poolLabel(pool)}</Typography>
                  <PoolPython text={pool.python} unfitReason={unfitReason} />
                </Box>
              </MenuItem>
            ) : (
              <MenuItem key={pool.id} value={pool.id}>
                {poolLabel(pool)}
              </MenuItem>
            )
          })}
        </Select>
      </FormControl>
      {needs}
      {refusal || (
        <Typography variant="caption" color="textSecondary">
          {placement.blockedTitle ?? 'The pool this plugin type runs in.'}
        </Typography>
      )}
    </Box>
  )
}
