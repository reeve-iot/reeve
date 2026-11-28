import type { WorkflowParameter } from '../types/workflow'

export function readStoredParameters(json: string | null | undefined): WorkflowParameter[] {
  let parsed: unknown
  try {
    parsed = JSON.parse(json || '[]')
  } catch {
    return []
  }
  if (!Array.isArray(parsed)) return []
  return parsed.filter(
    (entry): entry is WorkflowParameter =>
      typeof entry === 'object' && entry !== null && typeof (entry as { name?: unknown }).name === 'string',
  )
}
