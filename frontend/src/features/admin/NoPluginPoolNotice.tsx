import { Link as RouterLink } from 'react-router-dom'
import Alert from '@mui/material/Alert'
import Link from '@mui/material/Link'
import type { SxProps, Theme } from '@mui/material/styles'

export const NO_PLUGIN_POOL_TEXT =
  'Plugins cannot be installed or updated while no plugin pool exists. Create a pool in Settings > Plugins > Pools, run its process and make it the default.'

export function NoPluginPoolNotice({ sx }: { sx?: SxProps<Theme> }) {
  return (
    <Alert severity="warning" sx={sx} data-testid="no-plugin-pool-notice">
      {NO_PLUGIN_POOL_TEXT}{' '}
      <Link component={RouterLink} to="/app/admin/plugin-pools">Open the Pools tab</Link>
    </Alert>
  )
}
