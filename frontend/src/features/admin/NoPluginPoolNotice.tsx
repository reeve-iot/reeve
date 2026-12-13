import { Link as RouterLink } from 'react-router-dom'
import Alert from '@mui/material/Alert'
import Link from '@mui/material/Link'
import type { SxProps, Theme } from '@mui/material/styles'

export const NO_PLUGIN_POOL_TEXT =
  'Plugins cannot be installed or updated while no plugin pool exists. Create a pool in Settings > Plugins > Pools, run its process and make it the default.'

export const READING_POOLS_TITLE = 'Reading the plugin pools.'

export const POOLS_UNREADABLE_TEXT =
  'Plugins cannot be installed or updated because the plugin pools could not be read. Reload the page or check the pool hosts.'

export function NoPluginPoolNotice({ sx, failed = false }: { sx?: SxProps<Theme>; failed?: boolean }) {
  return (
    <Alert severity={failed ? 'error' : 'warning'} sx={sx} data-testid="no-plugin-pool-notice">
      {failed ? POOLS_UNREADABLE_TEXT : NO_PLUGIN_POOL_TEXT}{' '}
      <Link component={RouterLink} to="/app/admin/plugin-pools">Open the Pools tab</Link>
    </Alert>
  )
}
