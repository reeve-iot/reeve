import type { ClientFeatureFlags } from '../../contracts/generated/identity'
import type { NavigationGroup, NavigationItem } from '../layout/pluginNav'

export const ADVANCED_ONLY_INPAGE_PERMISSIONS: readonly string[] = [
  'dashboards.edit',
  'dashboards.manage',
]

function userCanSeeItem(
  item: NavigationItem,
  permissions: readonly string[],
  features: ClientFeatureFlags | undefined,
): boolean {
  if (item.requiredFeature && !(features?.[item.requiredFeature] ?? false)) return false
  if (!item.requiredPermissions || item.requiredPermissions.length === 0) return true
  return item.requiredPermissions.some((p) => permissions.includes(p))
}

function itemGatesAdvanced(
  item: NavigationItem,
  permissions: readonly string[],
  features: ClientFeatureFlags | undefined,
): boolean {
  if (!item.advancedOnly) return false
  const required = item.requiredPermissions
  if (!required || required.length === 0) return false
  return userCanSeeItem(item, permissions, features)
}

export function canUseAdvanced(
  permissions: readonly string[],
  navGroups: readonly NavigationGroup[],
  dashboardItem: NavigationItem,
  features?: ClientFeatureFlags,
): boolean {
  if (ADVANCED_ONLY_INPAGE_PERMISSIONS.some((p) => permissions.includes(p))) return true

  if (itemGatesAdvanced(dashboardItem, permissions, features)) return true
  return navGroups.some((group) =>
    group.items.some((item) => itemGatesAdvanced(item, permissions, features)),
  )
}
