import type { ReactNode } from 'react'
import { Navigate } from 'react-router-dom'
import { useHasAnyPermission } from './authStore'

interface RequirePermissionProps {
  anyOf: string[]
  redirectTo: string
  children: ReactNode
}

export function RequirePermission({ anyOf, redirectTo, children }: RequirePermissionProps) {
  const allowed = useHasAnyPermission(...anyOf)
  return allowed ? <>{children}</> : <Navigate to={redirectTo} replace />
}
