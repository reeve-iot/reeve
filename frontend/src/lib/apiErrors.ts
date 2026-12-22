export class ApiError extends Error {
  readonly status?: number
  readonly errorCode?: string
  readonly data?: unknown
  readonly retryAfterSeconds?: number

  constructor(message: string, status?: number, errorCode?: string, data?: unknown, retryAfterSeconds?: number) {
    super(message)
    this.name = 'ApiError'
    this.status = status
    this.errorCode = errorCode
    this.data = data
    this.retryAfterSeconds = retryAfterSeconds
  }
}

export const FEATURE_MANAGED_CODE = 'feature_managed'

export function isFeatureManagedCode(code: string | undefined): boolean {
  return code === FEATURE_MANAGED_CODE
}

export const CAPABILITY_SWITCHED_OFF_CODE = 'capability_switched_off'

export function isCapabilitySwitchedOffCode(code: string | undefined): boolean {
  return code === CAPABILITY_SWITCHED_OFF_CODE
}
