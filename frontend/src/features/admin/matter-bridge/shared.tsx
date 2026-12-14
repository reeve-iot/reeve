import type { ReactNode } from 'react'
import Alert from '@mui/material/Alert'
import Link from '@mui/material/Link'
import { Link as RouterLink } from 'react-router-dom'
import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { PageHeader } from '../../../components/PageHeader'
import { PageTabs } from '../../layout/PageTabs'
import { MATTER_BRIDGE_TABS } from '../../layout/pageTabsConfig'
import { usePermissions } from '../../auth/authStore'
import { useMatterBridgeApplication } from './matterBridgeApplication'

export function MatterBridgeShell({
  title,
  subtitle,
  children,
  deploymentShown = false,
}: {
  title: string
  subtitle: string
  children: ReactNode
  deploymentShown?: boolean
}) {
  const permissions = usePermissions()
  const canManage = permissions.includes('integrations.manage')
  const bridge = useMatterBridgeApplication(canManage)
  const notDeployed = !bridge.isLoading && !bridge.error && bridge.application === null

  if (!canManage) {
    return (
      <Box sx={{ p: 3 }}>
        <Alert severity="warning" role="alert">
          <Typography variant="body2" sx={{ fontWeight: 600 }}>Matter bridge settings are restricted</Typography>
          <Typography variant="body2" color="textSecondary">
            The current role does not include the integrations.manage permission.
          </Typography>
        </Alert>
      </Box>
    )
  }

  return (
    <Stack spacing={3} sx={{ p: 3 }}>
      <Box>
        <PageTabs tabs={MATTER_BRIDGE_TABS} ariaLabel="Matter bridge sections" />
      </Box>
      <PageHeader
        title={title}
        subtitle={subtitle}
        help="The Matter bridge is the recommended way to expose Reeve devices to Apple Home, Google Home and Alexa."
      />
      {notDeployed && !deploymentShown && <BridgeNotDeployedNotice />}
      {children}
    </Stack>
  )
}

function BridgeNotDeployedNotice() {
  return (
    <Alert severity="info" role="status" data-testid="matter-bridge-not-deployed">
      <Typography variant="body2" sx={{ fontWeight: 600 }}>
        The Matter bridge is not deployed
      </Typography>
      <Typography variant="body2" color="textSecondary" sx={{ mt: 0.5 }}>
        You can set everything here up now; Reeve stores it. Nothing is exposed to Apple, Google, Alexa or Home
        Assistant until the bridge runs. Deploy it on the{' '}
        <Link component={RouterLink} to="/app/admin/matter-bridge">
          Overview
        </Link>{' '}
        tab.
      </Typography>
    </Alert>
  )
}
