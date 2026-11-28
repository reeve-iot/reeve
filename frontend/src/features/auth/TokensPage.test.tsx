import { screen, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { describe, expect, it, vi } from 'vitest'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { buildUser } from '../../test/fixtures'
import { TokensPage } from './TokensPage'
import { useAuthStore } from './authStore'

describe('TokensPage', () => {
  it('renders the existing tokens from the API', async () => {
    server.use(
      http.get('/api/users/me/tokens', () =>
        HttpResponse.json([
          {
            id: '11111111-1111-1111-1111-111111111111',
            name: 'ci-pipeline',
            prefix: 'pat_AbCd',
            createdAtUtc: '2026-05-01T12:00:00Z',
            lastUsedAtUtc: '2026-05-19T08:00:00Z',
            expiresAtUtc: null,
            revokedAtUtc: null,
          },
        ]),
      ),
    )

    render(<TokensPage />)

    expect(await screen.findByText('ci-pipeline', undefined, { timeout: 5000 })).toBeInTheDocument()
    expect(screen.getByText('pat_AbCd')).toBeInTheDocument()
    expect(screen.getByText('Active')).toBeInTheDocument()
  }, 10000)

  it('shows the raw token exactly once after create and clears it on dismiss', async () => {
    const user = setupUser()
    Object.defineProperty(navigator, 'clipboard', {
      configurable: true,
      value: { writeText: vi.fn().mockResolvedValue(undefined) },
    })

    const issuedToken = 'pat_ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopq'
    server.use(
      http.get('/api/users/me/tokens', () => HttpResponse.json([])),
      http.post('/api/users/me/tokens', () =>
        HttpResponse.json(
          {
            id: '22222222-2222-2222-2222-222222222222',
            name: 'new-token',
            prefix: 'pat_WxYz',
            createdAtUtc: '2026-05-20T12:00:00Z',
            expiresAtUtc: null,
            token: issuedToken,
          },
          { status: 201 },
        ),
      ),
    )

    render(<TokensPage />)

    await screen.findByText(/no tokens yet/i, undefined, { timeout: 5000 })
    await user.click(screen.getByRole('button', { name: /create token/i }))

    const createDialog = await screen.findByRole('dialog')
    await user.click(within(createDialog).getByLabelText(/^name$/i))
    await user.paste('new-token')
    await user.click(within(createDialog).getByRole('button', { name: /create token/i }))

    expect(await screen.findByDisplayValue(issuedToken, undefined, { timeout: 5000 })).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: /copy to clipboard/i }))
    expect(navigator.clipboard.writeText).toHaveBeenCalledWith(issuedToken)

    await user.click(screen.getByRole('button', { name: /i have saved the token/i }))

    expect(screen.queryByDisplayValue(issuedToken)).not.toBeInTheDocument()
  }, 15000)

  it('keeps the list visible and disables the create control with the notice while personal access tokens are switched off', async () => {
    useAuthStore.setState({
      user: buildUser(['home.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], personalAccessTokens: false }),
      status: 'authenticated',
    })
    server.use(
      http.get('/api/users/me/tokens', () =>
        HttpResponse.json([
          {
            id: '11111111-1111-1111-1111-111111111111',
            name: 'ci-pipeline',
            prefix: 'pat_AbCd',
            createdAtUtc: '2026-05-01T12:00:00Z',
            lastUsedAtUtc: null,
            expiresAtUtc: null,
            revokedAtUtc: null,
          },
        ]),
      ),
    )

    render(<TokensPage />)

    expect(await screen.findByText('ci-pipeline', undefined, { timeout: 5000 })).toBeInTheDocument()
    expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /create token/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /revoke/i })).toBeEnabled()
  })
})
