import { useEffect } from 'react'
import { Navigate } from 'react-router-dom'

import { useCriticalAlerts } from '../alerts/useAttention'
import { useAuthStore } from '../auth/authStore'
import { dashboardItem, navigationGroups } from '../layout/navConfig'
import { LoadingSpinner } from '../ui/LoadingSpinner'
import { canSeeSystemPage } from '../system/systemTabs'
import { useViewMode } from '../viewMode/useViewMode'
import { criticalLandingDone, markCriticalLandingDone } from './criticalLanding'
import { HomeView } from './HomeView'

const ADVANCED_LANDING_PATH = '/app/dashboard'
const SYSTEM_LANDING_PATH = '/app/system'

export function LandingRoute() {
  const { mode } = useViewMode({ navGroups: navigationGroups, dashboardItem })
  const permissions = useAuthStore((state) => state.user?.permissions)
  const check = mode === 'advanced' && !!permissions && canSeeSystemPage(permissions) && !criticalLandingDone()
  const critical = useCriticalAlerts({ enabled: check })
  const settled = check && !critical.query.isPending
  useEffect(() => {
    if (settled) markCriticalLandingDone()
  }, [settled])

  if (mode === 'advanced') {
    if (check && critical.query.isPending) return <LoadingSpinner />
    return <Navigate to={check && critical.count > 0 ? SYSTEM_LANDING_PATH : ADVANCED_LANDING_PATH} replace />
  }

  return <HomeView />
}
