import { expect, type APIRequestContext } from '@playwright/test'

export async function resyncServerClock(api: APIRequestContext): Promise<void> {
  const response = await api.post('/api/test/clock/reset')
  expect(
    response.ok(),
    `reset the E2E server clock — ${response.status()} ${await response.text()}`,
  ).toBe(true)
}
