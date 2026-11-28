import type { ReactNode } from 'react'
import Alert from '@mui/material/Alert'
import Box from '@mui/material/Box'
import Stack from '@mui/material/Stack'
import Typography from '@mui/material/Typography'
import { PageHeader } from '../../../components/PageHeader'
import { PageTabs } from '../../layout/PageTabs'
import { MATTER_BRIDGE_TABS } from '../../layout/pageTabsConfig'
import { useAuthStore, usePermissions } from '../../auth/authStore'

export function MatterBridgeShell({
  title,
  subtitle,
  children,
}: {
  title: string
  subtitle: string
  children: ReactNode
}) {
  const permissions = usePermissions()
  const canManage = permissions.includes('integrations.manage')
  const bridgeDeployed = useAuthStore((state) => state.user?.features?.matterBridge ?? true)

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
      {!bridgeDeployed && <BridgeNotDeployedNotice />}
      {children}
    </Stack>
  )
}

function BridgeNotDeployedNotice() {
  return (
    <Alert severity="info" role="status">
      <Typography variant="body2" sx={{ fontWeight: 600 }}>
        The Matter bridge component is not deployed in this installation
      </Typography>
      <Typography variant="body2" color="textSecondary" sx={{ mt: 0.5 }}>
        You can set everything here up now — the settings below are stored by Reeve itself. Nothing
        will be exposed to Apple, Google, Alexa or Home Assistant until the bridge is running.
      </Typography>
      <Typography variant="body2" color="textSecondary" sx={{ mt: 1, fontWeight: 600 }}>
        To deploy it
      </Typography>
      <Typography variant="body2" color="textSecondary" component="div">
        <Box component="ul" sx={{ pl: 2.5, my: 0.5 }}>
          <li>
            <strong>Kubernetes (Helm):</strong> set <code>adapters.matterBridge.enabled: true</code>{' '}
            in your values and upgrade the release. The same value turns this notice off, so no
            second switch is needed. Any node can run it; pin it with{' '}
            <code>adapters.matterBridge.nodeSelector</code> only if some of your nodes cannot reach
            the network your Matter devices are on.
          </li>
          <li>
            <strong>Docker Compose:</strong> start the <code>matter-bridge</code> profile
            (<code>docker compose --profile matter-bridge up -d</code>) and set{' '}
            <code>FEATURES_MATTER_BRIDGE=true</code> so the backend reports it as deployed.
          </li>
        </Box>
      </Typography>
      <Typography variant="body2" color="textSecondary">
        The bridge needs to be on the same network segment as the phone or speaker that will pair
        with it — Matter discovery is link-local. The full checklist, including the IPv6 and mDNS
        pre-flight and the firewall rules, is in{' '}
        <code>docs/operations/matter-bridge.md</code>.
      </Typography>
    </Alert>
  )
}
