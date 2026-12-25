import { Link as RouterLink } from 'react-router-dom'
import Alert from '@mui/material/Alert'
import Link from '@mui/material/Link'
import type { SxProps, Theme } from '@mui/material/styles'

export function PythonRefusalNotice({ refusal, sx }: { refusal: string; sx?: SxProps<Theme> }) {
  return (
    <Alert severity="warning" sx={sx} data-testid="python-refusal">
      {refusal}{' '}
      <Link component={RouterLink} to="/app/admin/plugin-pools">Open the Pools tab</Link>
    </Alert>
  )
}
