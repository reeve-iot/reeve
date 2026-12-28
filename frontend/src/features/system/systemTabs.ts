import type { AlertBox } from '../../contracts/alertContracts'

export const SYSTEM_VIEW_PERMISSIONS = [
  'home.manage', 'integrations.view', 'integrations.manage', 'secrets.bind', 'automations.manage', 'devices.manage', 'egress.view',
] as const

export interface SystemTab {
  id: string
  label: string
  path: string
  permissions: readonly string[]
  area?: AlertBox
}

export const SYSTEM_BASE_PATH = '/app/system'

export const SYSTEM_TABS: readonly SystemTab[] = [
  { id: 'overview', label: 'Overview', path: '', permissions: SYSTEM_VIEW_PERMISSIONS },
  { id: 'alerts', label: 'Alerts', path: 'alerts', permissions: SYSTEM_VIEW_PERMISSIONS },
  { id: 'cluster', label: 'Cluster', path: 'cluster', permissions: ['home.manage'], area: 'Cluster' },
  { id: 'plugins', label: 'Plugins & workloads', path: 'plugins', permissions: ['integrations.view', 'integrations.manage'], area: 'PluginsAndWorkloads' },
  { id: 'automations', label: 'Automations & devices', path: 'automations', permissions: ['automations.manage', 'devices.manage'], area: 'AutomationsAndDevices' },
  { id: 'security', label: 'Security', path: 'security', permissions: ['secrets.bind', 'integrations.manage', 'egress.view', 'home.manage'], area: 'Security' },
]

export function tabHref(tab: SystemTab): string {
  return tab.path ? `${SYSTEM_BASE_PATH}/${tab.path}` : SYSTEM_BASE_PATH
}

export function canSeeSystemPage(permissions: readonly string[]): boolean {
  return SYSTEM_VIEW_PERMISSIONS.some((code) => permissions.includes(code))
}

export function visibleSystemTabs(permissions: readonly string[]): SystemTab[] {
  return SYSTEM_TABS.filter((tab) => tab.permissions.some((code) => permissions.includes(code)))
}
