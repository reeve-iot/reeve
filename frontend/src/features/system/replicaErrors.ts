import { SystemReplicaErrorCodes } from '../../contracts/systemStatusContracts'
import { ApiError } from '../../lib/http'

const MESSAGES: Record<string, string> = {
  [SystemReplicaErrorCodes.NotRunning]: 'This replica is no longer running.',
  [SystemReplicaErrorCodes.NoAnswer]: 'It did not answer. It may already be restarting.',
}

export function replicaErrorMessage(error: Error): string {
  return (error instanceof ApiError && MESSAGES[error.errorCode ?? '']) || error.message
}
