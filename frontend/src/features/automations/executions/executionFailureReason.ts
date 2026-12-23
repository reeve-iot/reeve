import type { ExecutionFailureReason } from '../../../contracts/automationContracts'

export function describeExecutionFailureReason(reason: ExecutionFailureReason): string {
  switch (reason) {
    case 'did-not-compile':
      return 'Refused at start: the workflow does not compile, so no step ran.'
    case 'compilation-unanswered':
      return 'Refused at start: whether the workflow compiles could not be answered, so no step ran.'
    case 'start-arguments-invalid':
      return 'Refused at start: its inputs did not fit the workflow\'s parameters, so no step ran.'
    case 'node-validation-refused':
      return 'Refused at start: a step of the workflow was refused by validation, so no step ran.'
    case 'cancelled-by-upgrade':
      return 'Cancelled by the upgrade: the run had not finished when Reeve was upgraded, and it is not resumed.'
  }
}

const INTERRUPTED_STEP_CODE = 'block_not_idempotent_during_recovery'

export function describeExecutionError(errorMessage: string): string {
  return errorMessage.startsWith(INTERRUPTED_STEP_CODE)
    ? 'Reeve was interrupted while a step ran. The step may or may not have taken effect, and it is not repeated on its own. '
      + 'Check the device, then start the workflow again.'
    : errorMessage
}
