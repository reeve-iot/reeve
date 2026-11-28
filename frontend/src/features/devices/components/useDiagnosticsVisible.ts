import { dashboardItem, navigationGroups } from '../../layout/navConfig'
import { useViewMode } from '../../viewMode/useViewMode'

export function useDiagnosticsVisible(): boolean {
  return useViewMode({ navGroups: navigationGroups, dashboardItem }).mode === 'advanced'
}
