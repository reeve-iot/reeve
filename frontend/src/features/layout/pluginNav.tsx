import ExtensionOutlinedIcon from '@mui/icons-material/ExtensionOutlined'
import HubOutlinedIcon from '@mui/icons-material/HubOutlined'
import DeviceHubOutlinedIcon from '@mui/icons-material/DeviceHubOutlined'
import SmartToyOutlinedIcon from '@mui/icons-material/SmartToyOutlined'
import WidgetsOutlinedIcon from '@mui/icons-material/WidgetsOutlined'
import type { PluginNavEntryResponse } from '../../contracts/generated/plugins'
import type { ClientFeatureFlags } from '../../contracts/generated/identity'
import { INTEGRATION_VIEW_PERMISSIONS } from '../auth/authStore'

export interface NavigationItem {
  to: string
  label: string
  requiredPermissions?: string[]
  icon: React.ReactNode
  matchPaths?: string[]
  exact?: boolean
  requiredFeature?: keyof ClientFeatureFlags
  basicHidden?: boolean
  basicOnly?: boolean
  advancedOnly?: boolean
}

export interface NavigationGroup {
  label: string
  items: NavigationItem[]
}

export const PLUGIN_NAV_GROUP_LABEL = 'Plugins'

function resolveNavIcon(icon: string | null | undefined): React.ReactNode {
  switch (icon) {
    case 'Hub':
    case 'HubOutlined':
      return <HubOutlinedIcon fontSize="small" />
    case 'DeviceHub':
    case 'DeviceHubOutlined':
      return <DeviceHubOutlinedIcon fontSize="small" />
    case 'SmartToy':
    case 'SmartToyOutlined':
      return <SmartToyOutlinedIcon fontSize="small" />
    case 'Widgets':
    case 'WidgetsOutlined':
      return <WidgetsOutlinedIcon fontSize="small" />
    default:
      return <ExtensionOutlinedIcon fontSize="small" />
  }
}

function userCanSee(item: NavigationItem, permissions: readonly string[]): boolean {
  if (!item.requiredPermissions || item.requiredPermissions.length === 0) return true
  return item.requiredPermissions.some((p) => permissions.includes(p))
}

export function buildPluginNavGroup(
  entries: readonly PluginNavEntryResponse[],
  permissions: readonly string[],
): NavigationGroup | null {
  const items: NavigationItem[] = entries.map((entry) => {
    const to = `/app/admin/plugins/${entry.instanceId}/view/${entry.viewId}`
    return {
      to,
      label: entry.label,
      requiredPermissions: INTEGRATION_VIEW_PERMISSIONS,
      matchPaths: [to],
      icon: resolveNavIcon(entry.icon),
      basicHidden: true,
      advancedOnly: true,
    }
  })

  const visible = items.filter((item) => userCanSee(item, permissions))
  if (visible.length === 0) return null
  return { label: PLUGIN_NAV_GROUP_LABEL, items: visible }
}

export function mergePluginNavGroup(
  staticGroups: readonly NavigationGroup[],
  entries: readonly PluginNavEntryResponse[],
  permissions: readonly string[],
): NavigationGroup[] {
  const pluginGroup = buildPluginNavGroup(entries, permissions)
  return pluginGroup ? [...staticGroups, pluginGroup] : [...staticGroups]
}

export function filterNavByMode(
  groups: readonly NavigationGroup[],
  mode: 'basic' | 'advanced',
): NavigationGroup[] {
  const drop = mode === 'advanced'
    ? (item: NavigationItem) => item.basicOnly === true
    : (item: NavigationItem) => item.basicHidden === true
  return groups
    .map((group) => ({ ...group, items: group.items.filter((item) => !drop(item)) }))
    .filter((group) => group.items.length > 0)
}
