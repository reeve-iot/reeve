import { useEffect, useRef } from 'react'
import { useQuery } from '@tanstack/react-query'
import { Link as RouterLink } from 'react-router-dom'
import Alert from '@mui/material/Alert'
import AlertTitle from '@mui/material/AlertTitle'
import Box from '@mui/material/Box'
import Link from '@mui/material/Link'
import { apiClient } from '../../lib/api'
import { queryKeys } from '../../lib/queryKeys'
import { useAuthStore } from '../auth/authStore'
import { useCriticalAlerts } from '../alerts/useAttention'
import { inSafeMode, safeModeReplicaIds } from '../system/replicaFacts'
import { canSeeSystemPage } from '../system/systemTabs'
import { useRecoveryRealtimeSync } from '../system/useRecoveryRealtimeSync'
import { useViewMode } from '../viewMode/useViewMode'
import { dashboardItem, navigationGroups } from './navConfig'

const BANNER_HEIGHT_VAR = '--reeve-banner-height'
const SAFE_MODE_KIND = 'cluster.safe_mode'

function useBannerHeight(visible: boolean) {
  const ref = useRef<HTMLDivElement | null>(null)
  useEffect(() => {
    const root = document.documentElement
    const element = ref.current
    if (!visible || !element) return undefined
    const publish = () => root.style.setProperty(BANNER_HEIGHT_VAR, `${element.offsetHeight}px`)
    publish()
    if (typeof ResizeObserver === 'undefined') return () => root.style.removeProperty(BANNER_HEIGHT_VAR)
    const observer = new ResizeObserver(publish)
    observer.observe(element)
    return () => { observer.disconnect(); root.style.removeProperty(BANNER_HEIGHT_VAR) }
  }, [visible])
  return ref
}

export function CriticalBanner() {
  useRecoveryRealtimeSync()
  const mayAsk = useAuthStore((state) => state.user !== null && canSeeSystemPage(state.user.permissions))
  const { mode } = useViewMode({ navGroups: navigationGroups, dashboardItem })
  const critical = useCriticalAlerts({ enabled: mayAsk })
  const mayReadRecovery = useAuthStore((state) => state.user?.permissions.includes('home.manage') ?? false)

  const statusQuery = useQuery({
    queryKey: queryKeys.recovery.status,
    queryFn: ({ signal }) => apiClient.recovery.getStatus(signal),
    enabled: mayReadRecovery,
    retry: false,
  })

  const status = statusQuery.data
  const affected = safeModeReplicaIds(status)
  const safeModeActive = inSafeMode(status)

  const others = critical.items.filter((alert) => !(safeModeActive && alert.kind === SAFE_MODE_KIND))
  const otherCount = Math.max(0, critical.count - (critical.items.length - others.length))
  const visible = safeModeActive || otherCount > 0
  const basic = mode === 'basic'
  const ref = useBannerHeight(visible)

  if (!visible) return null

  return (
    <Box
      ref={ref}
      sx={{
        position: 'sticky',
        top: 0,
        zIndex: (theme) => theme.zIndex.modal + 100,
      }}
      role="status"
      aria-live="polite"
    >
      {basic ? (
        <Box data-testid="critical-banner">
          <Alert severity="error" variant="filled" sx={{ borderRadius: 0, width: '100%' }}>
            <Link component={RouterLink} to="/app/system" underline="always" color="inherit" sx={{ fontWeight: 600 }}>
              Reeve needs an administrator&apos;s attention
            </Link>
          </Alert>
        </Box>
      ) : null}
      {!basic && safeModeActive ? (
        <Box data-testid="safe-mode-banner">
          <Alert severity="warning" variant="filled" sx={{ borderRadius: 0, width: '100%' }}>
            <AlertTitle>Safe mode active</AlertTitle>
            Non-essential features are disabled.{' '}
            <Link component={RouterLink} to="/app/system/cluster" underline="always" color="inherit" sx={{ fontWeight: 600 }}>
              Open Cluster
            </Link>
            {' '}to diagnose and restart.
            {affected.length > 0 ? (
              <Box component="span" sx={{ display: 'block', mt: 0.5, fontSize: '0.85rem' }} data-testid="safe-mode-banner-replicas">
                Affected {affected.length === 1 ? 'replica' : 'replicas'}: {affected.join(', ')}
              </Box>
            ) : null}
            {status?.reason ? (
              <Box component="span" sx={{ display: 'block', mt: 0.5, fontSize: '0.85rem' }}>
                Reason: {status.reason}
              </Box>
            ) : null}
          </Alert>
        </Box>
      ) : null}
      {!basic && otherCount > 0 ? (
        <Box data-testid="critical-banner">
          <Alert severity="error" variant="filled" sx={{ borderRadius: 0, width: '100%' }}>
            <AlertTitle>{otherCount === 1 ? 'Critical alert' : `${otherCount} critical alerts`}</AlertTitle>
            {others.map((alert) => (
              <Box key={alert.id} component="span" sx={{ display: 'block', overflowWrap: 'anywhere' }}>{alert.message}</Box>
            ))}
            <Link component={RouterLink} to="/app/system" underline="always" color="inherit" sx={{ fontWeight: 600, display: 'inline-block', mt: 0.5 }}>
              Open System status
            </Link>
          </Alert>
        </Box>
      ) : null}
    </Box>
  )
}
