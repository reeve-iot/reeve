import type { WorkflowDiffCanvas, WorkflowDiffModifiedNode } from '../../../../contracts/generated/automations'

const RETRY_CONFIG_KEYS = new Set(['retryEnabled', 'retryCount', 'retryBackoffSeconds'])

const FIELDS_SAID_ELSEWHERE = new Set(['configuration', 'errorPolicy'])

const FIELD_LABELS: Record<string, string> = {
  passthrough: 'passthrough',
  outputPorts: 'output ports',
  subCanvases: 'branches',
  blockTypeId: 'block type',
}

export function summariseNodeChanges(node: WorkflowDiffModifiedNode): string {
  const configs = Object.keys(node.configChanges).filter((key) => !RETRY_CONFIG_KEYS.has(key)).length
  const parts: string[] = []
  if (configs > 0) parts.push(`${configs} ${configs === 1 ? 'config' : 'configs'}`)
  if (node.errorPolicyChanged) parts.push('error policy')
  if (node.retryPolicyChanged) parts.push('retry policy')
  for (const field of node.changedFields) {
    if (!FIELDS_SAID_ELSEWHERE.has(field)) parts.push(FIELD_LABELS[field] ?? field)
  }
  return parts.length > 0 ? parts.join(', ') : 'changed'
}

const CANVAS_FIELD_LABELS: Record<string, string> = {
  nodes: 'node order',
  edges: 'edge order',
  outputMappings: 'output mappings',
}

export function summariseCanvasChanges(canvas: WorkflowDiffCanvas): string {
  return canvas.changedFields.map((field) => CANVAS_FIELD_LABELS[field] ?? field).join(', ')
}
