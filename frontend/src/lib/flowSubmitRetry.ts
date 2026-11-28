import { ApiError } from './http'

export const FLOW_OWNER_BUSY_ERROR_CODE = 'FLOW_OWNER_BUSY'

export const PLUGIN_TYPE_NOT_LOADED_ERROR_CODE = 'PLUGIN_TYPE_NOT_LOADED'

const RETRIED_ERROR_CODES: ReadonlySet<string> = new Set([FLOW_OWNER_BUSY_ERROR_CODE, PLUGIN_TYPE_NOT_LOADED_ERROR_CODE])

const RETRY_DELAY_MS = 1000
const RETRY_FOR_MS = 249_000

export async function submitWhileFlowUnavailable<T>(
  submit: () => Promise<T>,
  delay: (ms: number) => Promise<void> = (ms) => new Promise((resolve) => setTimeout(resolve, ms)),
  now: () => number = Date.now,
): Promise<T> {
  const giveUpAt = now() + RETRY_FOR_MS
  for (;;) {
    try {
      return await submit()
    } catch (error) {
      const retryable = error instanceof ApiError && RETRIED_ERROR_CODES.has(error.errorCode ?? '')
      if (!retryable || now() >= giveUpAt) {
        throw error
      }
      await delay(RETRY_DELAY_MS)
    }
  }
}
