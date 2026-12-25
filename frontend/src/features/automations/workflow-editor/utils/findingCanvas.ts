import type { BlockTypeDescriptor, CanvasFrame, CanvasPathSegment, WorkflowEdge, WorkflowNode } from '@reeve-iot/workflow-core'

export function openCanvasPath(canvasStack: readonly CanvasFrame[]): CanvasPathSegment[] {
  return canvasStack.map((frame) => ({ nodeId: frame.parentNodeId, branchName: frame.subCanvasName }))
}

export function sameCanvasPath(a: readonly CanvasPathSegment[], b: readonly CanvasPathSegment[]): boolean {
  return a.length === b.length && a.every((step, i) => step.nodeId === b[i]!.nodeId && step.branchName === b[i]!.branchName)
}

export function rootCanvasNodes(
  nodes: readonly WorkflowNode[],
  edges: readonly WorkflowEdge[],
  canvasStack: readonly CanvasFrame[],
): WorkflowNode[] {
  let childNodes: WorkflowNode[] = [...nodes]
  let childEdges: WorkflowEdge[] = [...edges]
  for (let i = canvasStack.length - 1; i >= 0; i--) {
    const frame = canvasStack[i]!
    const branch = { nodes: childNodes, edges: childEdges }
    childNodes = frame.nodes.map((node) =>
      node.id === frame.parentNodeId
        ? { ...node, subCanvases: { ...node.subCanvases, [frame.subCanvasName]: branch } }
        : node,
    )
    childEdges = frame.edges
  }
  return childNodes
}

export function canvasNodesAt(root: readonly WorkflowNode[], path: readonly CanvasPathSegment[]): readonly WorkflowNode[] | null {
  let nodes: readonly WorkflowNode[] = root
  for (const step of path) {
    const branch = nodes.find((node) => node.id === step.nodeId)?.subCanvases?.[step.branchName]
    if (!branch) return null
    nodes = branch.nodes
  }
  return nodes
}

export type CanvasOpening = { opens: true } | { opens: false; reason: string }

export function canvasOpening(
  root: readonly WorkflowNode[],
  path: readonly CanvasPathSegment[],
  blockTypes: readonly BlockTypeDescriptor[],
): CanvasOpening {
  let nodes: readonly WorkflowNode[] = root
  for (const step of path) {
    const container = nodes.find((node) => node.id === step.nodeId)
    if (!container) return { opens: false, reason: `the canvas holds no block '${step.nodeId}'` }
    const blockType = blockTypes.find((type) => type.blockTypeId === container.blockTypeId)
    if (!blockType) {
      return { opens: false, reason: `block '${step.nodeId}' is of type '${container.blockTypeId}', which the block catalogue does not have` }
    }
    if (!(blockType.subCanvasNames ?? []).includes(step.branchName)) {
      return { opens: false, reason: `'${blockType.displayName}' declares no branch '${step.branchName}'` }
    }
    nodes = container.subCanvases?.[step.branchName]?.nodes ?? []
  }
  return { opens: true }
}

export function canvasPathOfNode(root: readonly WorkflowNode[], nodeId: string): CanvasPathSegment[] | null {
  for (const node of root) {
    if (node.id === nodeId) return []
    for (const [branchName, branch] of Object.entries(node.subCanvases ?? {})) {
      const inner = canvasPathOfNode(branch.nodes, nodeId)
      if (inner) return [{ nodeId: node.id, branchName }, ...inner]
    }
  }
  return null
}

export function allNodes(root: readonly WorkflowNode[]): WorkflowNode[] {
  return root.flatMap((node) => [node, ...Object.values(node.subCanvases ?? {}).flatMap((branch) => allNodes(branch.nodes))])
}

export function allNodeIds(root: readonly WorkflowNode[]): string[] {
  return allNodes(root).map((node) => node.id)
}

function escapeReferencePart(text: string): string {
  return text.replace(/[%:#>/]/g, (character) => `%${character.codePointAt(0)!.toString(16).toUpperCase().padStart(2, '0')}`)
}

function unescapeReferencePart(text: string): string {
  return text.replace(/%(25|3A|23|3E|2F)/g, (_, code: string) => String.fromCodePoint(Number.parseInt(code, 16)))
}

export function findingBlockId(reference: string, knownIds: readonly string[] = []): string | null {
  let known: string | undefined
  let best = -1
  let bestEscaped = false
  for (const id of knownIds) {
    for (const escaped of [true, false]) {
      const written = escaped ? escapeReferencePart(id) : id
      if (!reference.startsWith(`node:${written}:`)) continue
      if (written.length > best || (written.length === best && escaped && !bestEscaped)) {
        known = id
        best = written.length
        bestEscaped = escaped
      }
    }
  }
  if (known !== undefined) return known
  const match = /^node:([^:]+):/.exec(reference)
  return match ? unescapeReferencePart(match[1]!) : null
}

export function storedBlockTypeId(definitionJson: string | null | undefined, nodeId: string): string | null {
  const find = (value: unknown): string | null => {
    if (!Array.isArray(value)) return null
    for (const node of value as Array<{ id?: unknown; blockTypeId?: unknown; subCanvases?: Record<string, { nodes?: unknown }> }>) {
      if (node?.id === nodeId) return typeof node.blockTypeId === 'string' ? node.blockTypeId : null
      for (const branch of Object.values(node?.subCanvases ?? {})) {
        const inner = find(branch?.nodes)
        if (inner) return inner
      }
    }
    return null
  }
  try {
    return find((JSON.parse(definitionJson ?? '') as { nodes?: unknown } | null)?.nodes)
  } catch {
    return null
  }
}
