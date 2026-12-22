import { useEffect, useRef } from 'react'
import { Link as RouterLink } from 'react-router-dom'
import Alert from '@mui/material/Alert'
import AlertTitle from '@mui/material/AlertTitle'
import Box from '@mui/material/Box'
import Link from '@mui/material/Link'
import { useAuthStore } from '../auth/authStore'
import { useCriticalAlerts } from '../alerts/useAttention'
import { canSeeSystemPage } from '../system/systemTabs'
import { useViewMode } from '../viewMode/useViewMode'
import { dashboardItem, navigationGroups } from './navConfig'

const BANNER_HEIGHT_VAR = '--reeve-banner-height'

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
  const mayAsk = useAuthStore((state) => state.user !== null && canSeeSystemPage(state.user.permissions))
  const { mode } = useViewMode({ navGroups: navigationGroups, dashboardItem })
  const critical = useCriticalAlerts({ enabled: mayAsk })
  const visible = critical.count > 0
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
      ) : (
        <Box data-testid="critical-banner">
          <Alert severity="error" variant="filled" sx={{ borderRadius: 0, width: '100%' }}>
            <AlertTitle>{critical.count === 1 ? 'Critical alert' : `${critical.count} critical alerts`}</AlertTitle>
            {critical.items.map((alert) => (
              <Box key={alert.id} component="span" sx={{ display: 'block', overflowWrap: 'anywhere' }}>{alert.message}</Box>
            ))}
            <Link component={RouterLink} to="/app/system" underline="always" color="inherit" sx={{ fontWeight: 600, display: 'inline-block', mt: 0.5 }}>
              Open System status
            </Link>
          </Alert>
        </Box>
      )}
    </Box>
  )
}
