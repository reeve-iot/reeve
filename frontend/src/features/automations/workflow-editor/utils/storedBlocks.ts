import {
  WORKFLOW_INPUT_BLOCK_TYPE_ID,
  WORKFLOW_OUTPUT_BLOCK_TYPE_ID,
  type CanvasPathSegment,
  type WorkflowNode,
} from '@reeve-iot/workflow-core'

export interface StoredBlock {
  id: string
  blockTypeId: string
  displayName?: string
  canvases: Record<string, StoredBlock[]>
}

interface RawBlock {
  id?: unknown
  blockTypeId?: unknown
  displayName?: unknown
  subCanvases?: Record<string, { nodes?: unknown } | null>
}

function toBlocks(value: unknown): StoredBlock[] {
  if (!Array.isArray(value)) return []
  return (value as Array<RawBlock | null>).flatMap((raw): StoredBlock[] => {
    if (typeof raw?.id !== 'string' || typeof raw.blockTypeId !== 'string') return []
    const canvases = Object.fromEntries(
      Object.entries(raw.subCanvases ?? {}).map(([name, canvas]) => [name, toBlocks(canvas?.nodes)]),
    )
    const displayName = typeof raw.displayName === 'string' && raw.displayName !== '' ? raw.displayName : undefined
    return [{ id: raw.id, blockTypeId: raw.blockTypeId, displayName, canvases }]
  })
}

export function readStoredBlocks(definitionJson: string | null | undefined): StoredBlock[] {
  try {
    return toBlocks((JSON.parse(definitionJson ?? '') as { nodes?: unknown } | null)?.nodes)
  } catch {
    return []
  }
}

export function ownBlockName(block: Pick<WorkflowNode, 'blockTypeId' | 'displayName'>): string | undefined {
  const boundary = block.blockTypeId === WORKFLOW_INPUT_BLOCK_TYPE_ID || block.blockTypeId === WORKFLOW_OUTPUT_BLOCK_TYPE_ID
  return boundary ? undefined : block.displayName
}

export function storedBlocksOfId(root: readonly StoredBlock[], id: string): StoredBlock[] {
  return root.flatMap((block) => [
    ...(block.id === id ? [block] : []),
    ...Object.values(block.canvases).flatMap((canvas) => storedBlocksOfId(canvas, id)),
  ])
}

export function storedBlockAt(
  root: readonly StoredBlock[], canvasPath: readonly CanvasPathSegment[], id: string,
): StoredBlock | undefined {
  let canvas: readonly StoredBlock[] = root
  for (const step of canvasPath) {
    canvas = canvas.find((block) => block.id === step.nodeId)?.canvases[step.branchName] ?? []
  }
  return canvas.find((block) => block.id === id)
}

export function agreedBlockName(root: readonly StoredBlock[], id: string, blockTypeId?: string): string | undefined {
  const names = new Set(
    storedBlocksOfId(root, id)
      .filter((block) => blockTypeId === undefined || block.blockTypeId === blockTypeId)
      .map(ownBlockName),
  )
  return names.size === 1 ? [...names][0] : undefined
}
