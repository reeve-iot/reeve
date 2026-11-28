import { ApiError } from '../../../lib/http'
import { compilationProblemSchema } from '../../../contracts/automationContracts'
import type { CompilationDiagnosticResponse } from '../../../contracts/generated/automations'

export interface DebugStartRefusal {
  detail: string
  diagnostics: CompilationDiagnosticResponse[]
}

export function readDebugStartRefusal(error: unknown): DebugStartRefusal {
  if (error instanceof ApiError) {
    const problem = compilationProblemSchema.safeParse(error.data)
    if (problem.success) return { detail: problem.data.detail, diagnostics: problem.data.diagnostics }
  }
  return { detail: error instanceof Error ? error.message : String(error), diagnostics: [] }
}

export function declaresNoInputs(inputParametersJson: string | null | undefined): boolean {
  if (!inputParametersJson) return true
  try {
    const declared: unknown = JSON.parse(inputParametersJson)
    return Array.isArray(declared) && declared.length === 0
  } catch {
    return false
  }
}
