export class CriticalCommandDeclinedError extends Error {
  constructor() {
    super('Not sent: the critical action was not confirmed.')
    this.name = 'CriticalCommandDeclinedError'
  }
}

export function isCriticalCommandDeclined(error: unknown): error is CriticalCommandDeclinedError {
  return error instanceof CriticalCommandDeclinedError
}
