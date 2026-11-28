import type { AlertBox } from '../../contracts/alertContracts'
import type { SystemStatusBox } from '../../contracts/systemStatusContracts'

export interface BoxInfo {
  label: string
  area: AlertBox
  overview?: boolean
}

const BOXES: ReadonlyArray<readonly [string, BoxInfo]> = [
  ['cluster', { label: 'Cluster', area: 'Cluster' }],
  ['plugins', { label: 'Plugins', area: 'PluginsAndWorkloads' }],
  ['workloads', { label: 'Workloads', area: 'PluginsAndWorkloads' }],
  ['gateway', { label: 'Gateway', area: 'PluginsAndWorkloads' }],
  ['roll', { label: 'Updates and plugin roll', area: 'PluginsAndWorkloads' }],
  ['version', { label: 'Version', area: 'PluginsAndWorkloads' }],
  ['automations', { label: 'Automations', area: 'AutomationsAndDevices' }],
  ['devices', { label: 'Devices', area: 'AutomationsAndDevices' }],
  ['secrets', { label: 'Secret providers', area: 'Security' }],
  ['security', { label: 'Key ring', area: 'Security' }],
  ['certificates', { label: 'Certificates', area: 'Security' }],
  ['egress', { label: 'Egress', area: 'Security' }],
  ['delivery', { label: 'Delivery', area: 'Cluster', overview: false }],
]

export const AREA_LABELS: Record<AlertBox, string> = {
  Cluster: 'Cluster',
  PluginsAndWorkloads: 'Plugins & workloads',
  AutomationsAndDevices: 'Automations & devices',
  Security: 'Security',
}

const INFO = new Map(BOXES)

export function boxTitleOrId(id: string): string {
  return INFO.get(id)?.label ?? id
}

export function boxInfo(id: string): BoxInfo {
  return INFO.get(id) ?? { label: id.charAt(0).toUpperCase() + id.slice(1), area: 'Cluster' }
}

export function isOverviewBox(id: string): boolean {
  return INFO.get(id)?.overview !== false
}

export function boxOrder(id: string): number {
  const index = BOXES.findIndex(([key]) => key === id)
  return index === -1 ? BOXES.length : index
}

export function isProblemBox(box: SystemStatusBox): boolean {
  return box.state === 'Attention' || box.state === 'Unavailable'
}

export const BOX_IDS: readonly string[] = BOXES.map(([id]) => id)
