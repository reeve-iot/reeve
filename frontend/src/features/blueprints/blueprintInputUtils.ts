import type {
  BlueprintInputDefinition,
  BlueprintInputValue,
  BlueprintTrustLevel,
} from '../../contracts/blueprintContracts'
import { ApiError } from '../../lib/apiErrors'
import { definitionHoldsScriptBlock } from '../automations/scriptingSwitch'

export const SCRIPT_APPROVAL_REQUIRED_CODE = 'script_approval_required'

export const DRAFT_DISCARD_REQUIRED_CODE = 'draft_discard_required'

export const ROLLBACK_INPUTS_REQUIRED_CODE = 'rollback_inputs_required'

export function parseInputsSchema(json?: string | null): BlueprintInputDefinition[] {
  if (!json) return []
  try {
    const parsed = JSON.parse(json) as unknown
    return Array.isArray(parsed) ? (parsed as BlueprintInputDefinition[]) : []
  } catch {
    return []
  }
}

export function parseBindings(json: string): Record<string, BlueprintInputValue> {
  try {
    const parsed = JSON.parse(json) as unknown
    if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
      return parsed as Record<string, BlueprintInputValue>
    }
  } catch {
  }
  return {}
}

export function rollbackInputsAsked(error: unknown): BlueprintInputDefinition[] | null {
  if (!(error instanceof ApiError) || error.errorCode !== ROLLBACK_INPUTS_REQUIRED_CODE) return null
  const json = (error.data as { inputsSchemaJson?: unknown } | null | undefined)?.inputsSchemaJson
  return parseInputsSchema(typeof json === 'string' ? json : null)
}

export function draftDiscardAsked(error: unknown): boolean {
  return error instanceof ApiError && error.errorCode === DRAFT_DISCARD_REQUIRED_CODE
}

export function scriptApprovalAsked(error: unknown): string[] | null {
  if (!(error instanceof ApiError) || error.errorCode !== SCRIPT_APPROVAL_REQUIRED_CODE) return null
  const ids = (error.data as { scriptNodeIds?: unknown } | null | undefined)?.scriptNodeIds
  return Array.isArray(ids) ? ids.filter((id): id is string => typeof id === 'string') : []
}

export function contentHoldsScriptBlock(contentJson: string | null | undefined): boolean {
  if (!contentJson) return false
  try {
    const content = JSON.parse(contentJson) as Record<string, unknown> | null
    if (!content || typeof content !== 'object') return false
    const definitions = Object.entries(content)
      .filter(([key, value]) => key.toLowerCase() === 'definitionjson' && typeof value === 'string')
      .map(([, value]) => value as string)
    return definitions.some(definitionHoldsScriptBlock)
  } catch {
    return false
  }
}

function isEmpty(v: BlueprintInputValue | undefined): boolean {
  if (v === null || v === undefined) return true
  if (typeof v === 'string') return v.trim() === ''
  if (typeof v === 'object' && 'start' in v) {
    return !v.start || !v.end
  }
  return false
}

/** Bindings exactly as the form shows them: the declared default, `false` for a boolean without one, otherwise unset. */
export function initialBindings(
  inputs: BlueprintInputDefinition[],
  prior?: Record<string, BlueprintInputValue>,
): Record<string, BlueprintInputValue> {
  const out: Record<string, BlueprintInputValue> = {}
  for (const input of inputs) {
    if (prior?.[input.name] !== undefined && prior[input.name] !== null) {
      out[input.name] = prior[input.name]
      continue
    }
    if (input.default !== undefined && input.default !== null) {
      out[input.name] = input.default
    } else if (input.selector.type === 'boolean') {
      out[input.name] = false
    }
  }
  return out
}

export function areBindingsComplete(
  inputs: BlueprintInputDefinition[],
  values: Record<string, BlueprintInputValue>,
): boolean {
  for (const input of inputs) {
    const v = values[input.name]
    if (typeof v === 'number' && Number.isNaN(v)) return false
    if (input.required === false) continue
    if (isEmpty(v)) {
      if (input.default !== undefined && input.default !== null) continue
      return false
    }
  }
  return true
}

export function needsScriptApproval(
  trustLevel: BlueprintTrustLevel | undefined,
  hasCSharpScriptNodes: boolean | undefined,
): boolean {
  return trustLevel === 'Community' && hasCSharpScriptNodes === true
}
