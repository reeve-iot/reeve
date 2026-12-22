import { Link as RouterLink, Navigate, Outlet, useLocation } from 'react-router-dom'
import { Box, Container, Stack, Tab, Tabs } from '@mui/material'
import { useAttention } from '../alerts/useAttention'
import { useAuthStore } from '../auth/authStore'
import type { AlertSeverity } from '../../contracts/alertContracts'
import { systemReplicasDetailSchema } from '../../contracts/generated/ops'
import { detailOf } from './detailOf'
import { StatusLine } from './StatusLine'
import { AreaTabLabel, TabBadge } from './TabBadge'
import { canSeeSystemPage, SYSTEM_TABS, tabHref, visibleSystemTabs, type SystemTab } from './systemTabs'
import { useSystemStatus } from './useSystemStatus'
import { PageHeader } from '../../components/PageHeader'

const EMPTY_PERMISSIONS: readonly string[] = []

function tabLabel(tab: SystemTab, attentionCount: number, worst: AlertSeverity | null) {
  if (tab.area) return <AreaTabLabel tab={tab} />
  return <TabBadge label={tab.label} count={tab.id === 'alerts' ? attentionCount : 0} worst={worst} />
}

export function SystemStatusPage() {
  const permissions = useAuthStore((state) => state.user?.permissions ?? EMPTY_PERMISSIONS)
  const location = useLocation()
  const status = useSystemStatus()
  const attention = useAttention()

  if (!canSeeSystemPage(permissions)) return <Navigate to="/app" replace />

  const cluster = status.data?.boxes.find((box) => box.id === 'cluster')
  const replicaCount = cluster ? detailOf(cluster, systemReplicasDetailSchema)?.replicas.length : undefined

  const tabs = visibleSystemTabs(permissions)
  const owner = [...SYSTEM_TABS].sort((a, b) => tabHref(b).length - tabHref(a).length)
    .find((tab) => location.pathname === tabHref(tab) || location.pathname.startsWith(`${tabHref(tab)}/`))
  const active = owner && tabs.includes(owner) ? owner : undefined

  return (
    <Container maxWidth="lg" sx={{ py: { xs: 2, sm: 4 }, px: { xs: 2, sm: 3 } }}>
      <Stack spacing={2.5}>
        <Box sx={{ pr: { lg: 7 } }}>
          <PageHeader
            title="System status"
            subtitle={
              status.data ? (
                <>
                  <span data-testid="system-version">
                    Reeve {status.data.version}{replicaCount === undefined ? '' : ` · ${replicaCount} ${replicaCount === 1 ? 'replica' : 'replicas'}`}
                  </span>
                  <span data-testid="system-sdk-version"> · SDK {status.data.sdkVersion}</span>
                </>
              ) : undefined
            }
          />
        </Box>
        <StatusLine
          status={status.data}
          isLoading={status.isLoading}
          error={status.error}
          onRetry={() => void status.refetch()}
        />
        {tabs.length > 1 ? (
          <Box sx={{ borderBottom: 1, borderColor: 'divider' }}>
            <Tabs value={active?.id ?? false} aria-label="System status sections" variant="scrollable" scrollButtons="auto">
              {tabs.map((tab) => (
                <Tab key={tab.id} value={tab.id} component={RouterLink} to={tabHref(tab)} label={tabLabel(tab, attention.count, attention.worst)} />
              ))}
            </Tabs>
          </Box>
        ) : null}
        <Outlet />
      </Stack>
    </Container>
  )
}
