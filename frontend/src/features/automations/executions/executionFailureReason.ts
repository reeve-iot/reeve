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
