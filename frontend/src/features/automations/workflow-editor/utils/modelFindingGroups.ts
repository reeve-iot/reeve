import type { CanvasPathSegment, WorkflowNode } from '@reeve-iot/workflow-core'
import type { DeviceModelFinding } from '../../../../contracts/alertContracts'
import { allNodeIds, canvasPathOfNode, findingBlockId } from './findingCanvas'

export interface ModelFindingGroup {
  blockId: string | null
  canvasPath: CanvasPathSegment[] | null
  findings: DeviceModelFinding[]
}

export function groupModelFindingsByBlock(findings: readonly DeviceModelFinding[], root: readonly WorkflowNode[]): ModelFindingGroup[] {
  const groups = new Map<string, ModelFindingGroup>()
  const knownIds = allNodeIds(root)
  for (const finding of findings) {
    const blockId = findingBlockId(finding.reference, knownIds)
    const key = blockId ?? ''
    const group = groups.get(key) ?? { blockId, canvasPath: blockId === null ? null : canvasPathOfNode(root, blockId), findings: [] }
    group.findings.push(finding)
    groups.set(key, group)
  }
  const rank = (group: ModelFindingGroup) => (group.findings.some((finding) => finding.severity === 'Error') ? 0 : 1)
  return [...groups.values()].sort((a, b) => rank(a) - rank(b))
}
