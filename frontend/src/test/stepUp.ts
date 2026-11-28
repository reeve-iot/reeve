import { screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import type { UserEvent } from '@testing-library/user-event'
import { server } from './server'

export const TEST_STEP_UP_TOKEN = 'test-step-up-token'

export function serveStepUpCeremony(): void {
  server.use(
    http.post('/api/users/me/step-up/begin', () =>
      HttpResponse.json({ challengeToken: 'test-challenge', availableMethods: ['totp'] })),
    http.post('/api/users/me/step-up/verify', () =>
      HttpResponse.json({ stepUpToken: TEST_STEP_UP_TOKEN, expiresAt: '2099-01-01T00:00:00Z' })),
  )
}

export async function answerStepUpCeremony(user: UserEvent): Promise<void> {
  const code = await screen.findByLabelText(/authenticator code/i, {}, { timeout: 8000 })
  await user.type(code, '123456')
  await user.click(screen.getByRole('button', { name: /^confirm$/i }))
  await waitFor(
    () => {
      if (screen.queryByLabelText(/authenticator code/i) !== null) {
        throw new Error('the step-up ceremony is still open')
      }
    },
    { timeout: 8000 },
  )
}
