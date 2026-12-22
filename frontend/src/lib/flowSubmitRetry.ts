import { ApiError } from './http'

export const PLUGIN_TYPE_NOT_LOADED_ERROR_CODE = 'PLUGIN_TYPE_NOT_LOADED'

const RETRY_DELAY_MS = 1000
const RETRY_FOR_MS = 249_000

export async function submitWhilePluginLoads<T>(
  submit: () => Promise<T>,
  delay: (ms: number) => Promise<void> = (ms) => new Promise((resolve) => setTimeout(resolve, ms)),
  now: () => number = Date.now,
): Promise<T> {
  const giveUpAt = now() + RETRY_FOR_MS
  for (;;) {
    try {
      return await submit()
    } catch (error) {
      const retryable = error instanceof ApiError && error.errorCode === PLUGIN_TYPE_NOT_LOADED_ERROR_CODE
      if (!retryable || now() >= giveUpAt) {
        throw error
      }
      await delay(RETRY_DELAY_MS)
    }
  }
}
