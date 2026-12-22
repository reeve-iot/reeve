import type { WorkflowExecutionDetailResponse } from '../../../contracts/automationContracts'

export function attemptOf(item: { attemptNumber?: number }): number {
  return item.attemptNumber ?? 1
}

export function hasSeveralAttempts(execution: WorkflowExecutionDetailResponse): boolean {
  return new Set([...(execution.steps ?? []), ...execution.entries].map(attemptOf)).size > 1
}
