import { ApiError } from '../../lib/http'

const STEP_UP_REQUIRED_DETAIL = 'step_up_required'

export const STEP_UP_RETRY_PASSWORD_MESSAGE =
  'That password was not accepted. Your confirmation still counts, so just try the password again — '
  + 'this will not use another backup code.'

export const STEP_UP_EXPIRED_MESSAGE =
  'Your confirmation has expired. You will need to confirm with your second factor again — and if you '
  + 'confirm with a backup code, that uses up another one.'

export const STEP_UP_ACTION_FAILED_MESSAGE = 'That did not work. Try again in a moment.'

export interface GatedFailure {
  message: string
  stepUpSurvived: boolean
}

export function describeGatedFailure(error: Error): GatedFailure {
  if (error instanceof ApiError && error.message === STEP_UP_REQUIRED_DETAIL) {
    return { message: STEP_UP_EXPIRED_MESSAGE, stepUpSurvived: false }
  }
  if (error instanceof ApiError && error.status === 401) {
    return { message: STEP_UP_RETRY_PASSWORD_MESSAGE, stepUpSurvived: true }
  }
  return { message: STEP_UP_ACTION_FAILED_MESSAGE, stepUpSurvived: true }
}
