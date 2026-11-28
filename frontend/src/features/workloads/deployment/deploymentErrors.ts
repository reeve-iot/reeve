import { ApiError } from '../../../lib/http'
import {
  workloadCommandConflictResponseSchema,
  type WorkloadCommandConflictResponse,
} from '../../../contracts/generated/workloads'

export const UPDATE_IN_PROGRESS_MESSAGE =
  'An update is in progress for this plugin. Try again after it finishes.'

export function asCommandConflict(
  error: unknown,
): WorkloadCommandConflictResponse | null {
  if (!(error instanceof ApiError) || error.status !== 409) return null
  const parsed = workloadCommandConflictResponseSchema.safeParse(error.data)
  return parsed.success ? parsed.data : null
}

export type RelocateConflictCode =
  | 'NotMutable'
  | 'SelectorNotRepresentable'
  | 'AdoptedClaimNotRelocatable'
  | 'Unknown'

export interface RelocateConflict {
  code: RelocateConflictCode
  message: string
}

type RelocateErrorCode = 'NotMutable' | 'SelectorNotRepresentable' | 'AdoptedClaimNotRelocatable'

const RELOCATE_CODE_MESSAGES: Record<RelocateErrorCode, string> = {
  NotMutable:
    'This workload cannot be relocated right now — an update or another mutation is in progress. Try again once it settles.',
  SelectorNotRepresentable:
    'The chosen node selector cannot be represented on this provider. Pick a selector the provider supports.',
  AdoptedClaimNotRelocatable:
    'This workload is bound to an adopted (install-time) volume claim that cannot be relocated. Relocation is not available for it.',
}

function isRelocateErrorCode(code: string | undefined): code is RelocateErrorCode {
  return (
    code === 'NotMutable' ||
    code === 'SelectorNotRepresentable' ||
    code === 'AdoptedClaimNotRelocatable'
  )
}

export function asRelocateConflict(error: unknown): RelocateConflict | null {
  if (!(error instanceof ApiError) || error.status !== 409) return null

  if (isRelocateErrorCode(error.errorCode)) {
    return { code: error.errorCode, message: RELOCATE_CODE_MESSAGES[error.errorCode] }
  }

  return { code: 'Unknown', message: error.message }
}

export function errorMessage(error: unknown, fallback: string): string {
  if (error instanceof Error && error.message) return error.message
  return fallback
}
