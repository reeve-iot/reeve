import type { ReactNode } from 'react'

import { dashboardItem, navigationGroups } from '../layout/navConfig'
import { useViewMode } from './useViewMode'

export interface ModeRouteProps {
  basic: ReactNode
  advanced: ReactNode
}

export function ModeRoute({ basic, advanced }: ModeRouteProps) {
  const { mode } = useViewMode({ navGroups: navigationGroups, dashboardItem })
  return <>{mode === 'basic' ? basic : advanced}</>
}
