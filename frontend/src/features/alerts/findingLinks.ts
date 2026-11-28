import type { DeviceModelFinding, FindingObjectType } from '../../contracts/alertContracts'

export const OPEN_EDITOR_PARAM = 'edit'

export const FINDING_OBJECT_LABELS: Record<FindingObjectType, string> = {
  device: 'Device',
  automation: 'Automation',
  scene: 'Scene',
  workflow: 'Workflow',
  babymonitor: 'Baby monitor profile',
  'utility-meter': 'Utility meter',
}

export function findingEditorRoute(finding: Pick<DeviceModelFinding, 'objectType' | 'objectId'>): string {
  const id = encodeURIComponent(finding.objectId)
  switch (finding.objectType) {
    case 'device': return `/app/logical-devices/${id}`
    case 'automation': return `/app/automations?${OPEN_EDITOR_PARAM}=${id}`
    case 'scene': return `/app/scenes?${OPEN_EDITOR_PARAM}=${id}`
    case 'workflow': return `/app/workflows?${OPEN_EDITOR_PARAM}=${id}`
    case 'babymonitor': return `/app/baby-monitor?${OPEN_EDITOR_PARAM}=${id}`
    case 'utility-meter': return `/app/utility/meters?${OPEN_EDITOR_PARAM}=${id}`
  }
}
