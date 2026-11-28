import { Navigate, Outlet } from 'react-router-dom'
import { FullPageMessage } from '../ui/States'
import { POST_AUTH_LANDING_PATH } from './postAuthLanding'
import { useAuthStore } from './authStore'

export function PublicOnlyRoute() {
  const status = useAuthStore((state) => state.status)
  const lowBackupCodes = useAuthStore((state) => state.lowBackupCodes)

  if (status === 'unknown') {
    return <FullPageMessage title="Loading Reeve" description="Preparing your session…" showSpinner />
  }

  if (status === 'authenticated') {
    if (lowBackupCodes) {
      return <Navigate to="/backup-codes-low" replace />
    }
    return <Navigate to={POST_AUTH_LANDING_PATH} replace />
  }

  if (status === 'pending-password-change') {
    return <Navigate to="/change-password" replace />
  }

  return <Outlet />
}

export function RequireAuth() {
  const status = useAuthStore((state) => state.status)
  const user = useAuthStore((state) => state.user)

  if (status === 'unknown') {
    return <FullPageMessage title="Loading Reeve" description="Preparing your session…" showSpinner />
  }

  if (status === 'pending-password-change') {
    return <Navigate to="/change-password" replace />
  }

  if (status !== 'authenticated' || !user) {
    return <Navigate to="/login" replace />
  }

  return <Outlet />
}

export function PendingPasswordChangeRoute() {
  const status = useAuthStore((state) => state.status)

  if (status === 'unknown') {
    return <FullPageMessage title="Loading Reeve" description="Preparing your session…" showSpinner />
  }

  if (status === 'authenticated') {
    return <Navigate to={POST_AUTH_LANDING_PATH} replace />
  }

  if (status !== 'pending-password-change') {
    return <Navigate to="/login" replace />
  }

  return <Outlet />
}
