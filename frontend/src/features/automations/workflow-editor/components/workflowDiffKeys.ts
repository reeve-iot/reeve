import type { CanvasFrame } from '@reeve-iot/workflow-core'
import type {
  WorkflowDiffCanvasStep,
  WorkflowDiffModifiedNode,
  WorkflowDiffNode,
} from '../../../../contracts/generated/automations'

export type DiffHighlightStatus = 'added' | 'removed' | 'modified'

export function canvasPathKey(path: readonly WorkflowDiffCanvasStep[]): string {
  return path.map((step) => `${step.nodeId}\u0000${step.subCanvas}`).join('\u0001')
}

export function sameCanvasPath(a: readonly WorkflowDiffCanvasStep[], b: readonly WorkflowDiffCanvasStep[]): boolean {
  return canvasPathKey(a) === canvasPathKey(b)
}

export function diffItemKey(canvasPath: readonly WorkflowDiffCanvasStep[], id: string): string {
  return `${canvasPathKey(canvasPath)}#${id}`
}

export function canvasStackToPath(canvasStack: readonly Pick<CanvasFrame, 'parentNodeId' | 'subCanvasName'>[]): WorkflowDiffCanvasStep[] {
  return canvasStack.map((frame) => ({ nodeId: frame.parentNodeId, subCanvas: frame.subCanvasName }))
}

export function describeCanvasPath(
  path: readonly WorkflowDiffCanvasStep[],
  containerName: (ancestors: readonly WorkflowDiffCanvasStep[], nodeId: string) => string | undefined = () => undefined,
): string {
  if (path.length === 0) return 'the main canvas'
  return path.map((step, i) => `${step.subCanvas} of ${containerName(path.slice(0, i), step.nodeId) ?? step.nodeId}`).join(' → ')
}

export function computeCanvasDiffHighlights(
  diff: { addedNodes: WorkflowDiffNode[]; removedNodes: WorkflowDiffNode[]; modifiedNodes: WorkflowDiffModifiedNode[] } | undefined,
  currentPath: readonly WorkflowDiffCanvasStep[],
  side: 'A' | 'B',
): Record<string, DiffHighlightStatus> {
  if (!diff) return {}
  const h: Record<string, DiffHighlightStatus> = {}
  const ownSideNodes = side === 'A' ? diff.removedNodes : diff.addedNodes
  const ownSideStatus: DiffHighlightStatus = side === 'A' ? 'removed' : 'added'
  ownSideNodes.filter((n) => sameCanvasPath(n.canvasPath, currentPath)).forEach((n) => { h[n.id] = ownSideStatus })
  diff.modifiedNodes.filter((n) => sameCanvasPath(n.canvasPath, currentPath)).forEach((n) => { h[n.id] = 'modified' })
  return h
}
