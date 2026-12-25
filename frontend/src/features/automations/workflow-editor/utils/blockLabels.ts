import {
  WORKFLOW_INPUT_NODE_ID,
  WORKFLOW_OUTPUT_NODE_ID,
  type BlockTypeDescriptor,
  type CanvasPathSegment,
  type WorkflowNode,
} from '@reeve-iot/workflow-core'
import { canvasNodesAt, canvasPathOfNode } from './findingCanvas'

type Nodes = readonly WorkflowNode[]
type BlockTypes = readonly BlockTypeDescriptor[]

export function blockTypeName(node: WorkflowNode, blockTypes: BlockTypes): string {
  return blockTypes.find((type) => type.blockTypeId === node.blockTypeId)?.displayName ?? node.blockTypeId
}

export function blockLabel(
  nodeId: string | null,
  canvasPath: readonly CanvasPathSegment[],
  rootNodes: Nodes,
  blockTypes: BlockTypes,
): string {
  if (nodeId === null) return 'General'
  if (nodeId === WORKFLOW_OUTPUT_NODE_ID) return 'Workflow output'
  if (nodeId === WORKFLOW_INPUT_NODE_ID) return 'Workflow input'
  const canvasNodes = canvasNodesAt(rootNodes, canvasPath) ?? []
  const node = canvasNodes.find((n) => n.id === nodeId)
  if (!node) return 'Unknown block'
  const sameType = canvasNodes.filter((n) => n.blockTypeId === node.blockTypeId)
  if (sameType.length <= 1) return blockTypeName(node, blockTypes)
  const ordinal = sameType.findIndex((n) => n.id === nodeId) + 1
  return `${blockTypeName(node, blockTypes)} (${ordinal} of ${sameType.length})`
}

export function describeCanvas(canvasPath: readonly CanvasPathSegment[], rootNodes: Nodes, blockTypes: BlockTypes): string {
  return canvasPath.length === 0
    ? ''
    : ` in ${canvasPath.map((step, i) => step.branchName + ' of ' + blockLabel(step.nodeId, canvasPath.slice(0, i), rootNodes, blockTypes)).join(' → ')}`
}

export function canvasLabel(
  nodeId: string | null,
  canvasPath: readonly CanvasPathSegment[],
  rootNodes: Nodes,
  blockTypes: BlockTypes,
): string {
  return `${blockLabel(nodeId, canvasPath, rootNodes, blockTypes)}${describeCanvas(canvasPath, rootNodes, blockTypes)}`
}

export function labelOfBlockId(nodeId: string, rootNodes: Nodes, blockTypes: BlockTypes): string | null {
  const canvasPath = canvasPathOfNode(rootNodes, nodeId)
  return canvasPath === null ? null : canvasLabel(nodeId, canvasPath, rootNodes, blockTypes)
}
