import Box from '@mui/material/Box'
import Typography from '@mui/material/Typography'
import type { PluginReleasePython as ReleasePython } from '../../contracts/generated/plugins'

export function PluginReleasePython({ python }: { python: ReleasePython | null | undefined }) {
  if (!python) return null
  return (
    <Box sx={{ minWidth: 180 }}>
      <Typography variant="caption" color="textSecondary" sx={{ display: 'block' }}>
        Runs on {python.needed}
      </Typography>
      {python.refusal && (
        <Typography variant="caption" color="warningText" sx={{ display: 'block' }}>{python.refusal}</Typography>
      )}
    </Box>
  )
}
