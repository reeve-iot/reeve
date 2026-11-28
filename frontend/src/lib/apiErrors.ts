export class ApiError extends Error {
  readonly status?: number
  readonly errorCode?: string
  readonly data?: unknown
  readonly retryAfterSeconds?: number
  clusterNotice?: string

  constructor(message: string, status?: number, errorCode?: string, data?: unknown, retryAfterSeconds?: number) {
    super(message)
    this.name = 'ApiError'
    this.status = status
    this.errorCode = errorCode
    this.data = data
    this.retryAfterSeconds = retryAfterSeconds
  }
}

export class WriteUnconfirmedError extends ApiError {
  constructor(message: string, status?: number, errorCode?: string, data?: unknown, retryAfterSeconds?: number) {
    super(message, status, errorCode, data, retryAfterSeconds)
    this.name = 'WriteUnconfirmedError'
  }
}

export class WriteRefusedError extends ApiError {
  constructor(message: string, status?: number, errorCode?: string, data?: unknown, retryAfterSeconds?: number) {
    super(message, status, errorCode, data, retryAfterSeconds)
    this.name = 'WriteRefusedError'
  }
}

export const WRITE_UNCONFIRMED_CODE = 'write_unconfirmed'
export const WRITE_REFUSED_CODE = 'write_refused'

const ADMISSION_CODES: ReadonlySet<string> = new Set(['replica_not_serving', 'replica_fenced', 'replica_behind'])

export function isAdmissionCode(code: string | undefined): boolean {
  return code !== undefined && ADMISSION_CODES.has(code)
}

export function isClusterRefusalCode(code: string | undefined): boolean {
  return isAdmissionCode(code) || code === WRITE_REFUSED_CODE
}

export const FEATURE_MANAGED_CODE = 'feature_managed'

export function isFeatureManagedCode(code: string | undefined): boolean {
  return code === FEATURE_MANAGED_CODE
}

export const CAPABILITY_SWITCHED_OFF_CODE = 'capability_switched_off'

export function isCapabilitySwitchedOffCode(code: string | undefined): boolean {
  return code === CAPABILITY_SWITCHED_OFF_CODE
}

export const WRITE_UNCONFIRMED_TITLE = 'Not confirmed'
export const WRITE_REFUSED_TITLE = 'Not saved'
export const WRITE_UNCONFIRMED_NOTICE = 'Saved, but not every server has confirmed it yet. Refreshing.'
export const WRITE_REFUSED_NOTICE = 'That change may not have been saved. Refreshing.'
export const ADMISSION_REFUSED_MESSAGE = 'This server is not ready to handle the request. Please try again in a moment.'

export function readClusterNotice(error: unknown): string | undefined {
  const notice = (error as { clusterNotice?: unknown } | null | undefined)?.clusterNotice
  return typeof notice === 'string' && notice.length > 0 ? notice : undefined
}
