import { screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { renderApp, renderWithDataRouter, warmUpRoute } from '../../../test/render'
import { buildUser } from '../../../test/fixtures'
import { server } from '../../../test/server'
import { useAuthStore } from '../authStore'
import { clearProviderRoundTrip, rememberProviderProof } from '../stepUpProviderRoundTrip'
import { BackupCodesLowPage } from '../BackupCodesLowPage'

beforeAll(async () => {
  await warmUpRoute(
    { path: '/login', status: 'anonymous' },
    (wait) => screen.findByRole('button', { name: /^sign in$/i }, wait),
  )
})

const SETTLE = { timeout: 8000 }

const WARNING = /backup codes are running low/i
afterEach(() => vi.useRealTimers())

function signedIn(lowBackupCodes: boolean) {
  return {
    requiresPasswordChange: false,
    requires2Fa: false,
    challengeToken: null,
    user: buildUser(['devices.view']),
    lowBackupCodes,
  }
}

async function signInWithPassword(user: ReturnType<typeof setupUser>) {
  await user.type(await screen.findByLabelText(/user name/i), 'ada')
  await user.type(screen.getByLabelText(/password/i), 'pw')
  await user.click(screen.getByRole('button', { name: /^sign in$/i }))
}

describe('backup-codes-low interstitial', () => {
  it('disables Generate new codes and shows the notice while account self-service is off', async () => {
    useAuthStore.setState({
      user: buildUser(['devices.view'], ['Administrator'], { matterBridge: true, managedFeatures: [], accountSelfService: false }),
      status: 'authenticated',
    })
    renderWithDataRouter(<BackupCodesLowPage />, { path: '/backup-codes-low' })

    expect(await screen.findByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /generate new codes/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /later/i })).toBeEnabled()
  })

  it('shows and discards a mismatched provider proof on the originating host', async () => {
    clearProviderRoundTrip()
    useAuthStore.setState({ user: buildUser(), status: 'authenticated' })
    rememberProviderProof({
      purpose: 'reveal_secret', token: 'wrong-purpose', expiresAt: '2099-01-01T00:00:00Z',
      returnTo: '/backup-codes-low',
    })
    renderWithDataRouter(<BackupCodesLowPage />, { path: '/backup-codes-low' })

    expect(await screen.findByText(/did not match this action and was discarded/i)).toBeInTheDocument()
    expect(window.sessionStorage.getItem('reeve.stepup.proof')).toBeNull()
  })

  it('shows an expired provider proof on the originating host', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-10-07T12:00:00Z'))
    clearProviderRoundTrip()
    useAuthStore.setState({ user: buildUser(), status: 'authenticated' })
    rememberProviderProof({
      purpose: 'regenerate_backup_codes', token: 'expired', expiresAt: '2026-10-07T12:05:00Z',
      returnTo: '/backup-codes-low',
    })
    vi.setSystemTime(new Date('2026-10-07T12:05:00Z'))
    renderWithDataRouter(<BackupCodesLowPage />, { path: '/backup-codes-low' })

    expect(await screen.findByText(/confirmation expired/i)).toBeInTheDocument()
    expect(window.sessionStorage.getItem('reeve.stepup.proof')).toBeNull()
  })

  it('holds a matching provider proof until the user re-enters the password and continues', async () => {
    const user = setupUser()
    useAuthStore.setState({ user: buildUser(), status: 'authenticated' })
    rememberProviderProof({
      purpose: 'regenerate_backup_codes', token: 'provider-proof', expiresAt: '2099-01-01T00:00:00Z',
      returnTo: '/backup-codes-low',
    })
    server.use(http.post('/api/users/me/2fa/backup-codes/regenerate', async ({ request }) => {
      expect(await request.json()).toEqual({ currentPassword: 'password-again', stepUpToken: 'provider-proof' })
      return HttpResponse.json({ backupCodes: ['FIRST-ONE'] })
    }))
    renderWithDataRouter(<BackupCodesLowPage />, { path: '/backup-codes-low' })

    expect(await screen.findByText(/confirmation is ready/i)).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /generate new codes/i }))
    await user.type(screen.getByLabelText(/current password/i), 'password-again')
    await user.click(screen.getByRole('button', { name: /^continue$/i }))

    expect(await screen.findByText('FIRST-ONE')).toBeInTheDocument()
    expect(screen.queryByText(/confirm it's you/i)).not.toBeInTheDocument()
  })

  it('routes to the warning when the login says the codes are low', async () => {
    server.use(http.post('/api/auth/login', () => HttpResponse.json(signedIn(true))))
    const user = setupUser()
    await renderApp({ path: '/login', status: 'anonymous' })

    await signInWithPassword(user)

    expect(await screen.findByText(WARNING, {}, SETTLE)).toBeInTheDocument()
  })

  it('routes to the warning when the SECOND FACTOR is what finished the sign-in', async () => {
    server.use(
      http.post('/api/auth/login', () => HttpResponse.json({
        requiresPasswordChange: false,
        requires2Fa: true,
        challengeToken: 'challenge-1',
        availableMethods: ['totp'],
        user: null,
        lowBackupCodes: false,
      })),
      http.post('/api/auth/2fa/verify', () => HttpResponse.json(signedIn(true))),
    )
    const user = setupUser()
    await renderApp({ path: '/login', status: 'anonymous' })

    await signInWithPassword(user)
    await user.type(await screen.findByLabelText(/authenticator code/i, undefined, SETTLE), '123456')
    await user.click(screen.getByRole('button', { name: /^verify$/i }))

    expect(await screen.findByText(WARNING, {}, SETTLE)).toBeInTheDocument()
  })

  it('lets the user continue without generating', async () => {
    server.use(http.post('/api/auth/login', () => HttpResponse.json(signedIn(true))))
    const user = setupUser()
    await renderApp({ path: '/login', status: 'anonymous' })

    await signInWithPassword(user)
    await user.click(await screen.findByRole('button', { name: /later/i }, SETTLE))

    await waitFor(() => expect(screen.queryByText(WARNING)).not.toBeInTheDocument(), SETTLE)
  })

  it('does not interrupt a login with plenty of codes left', async () => {
    server.use(http.post('/api/auth/login', () => HttpResponse.json(signedIn(false))))
    const user = setupUser()
    await renderApp({ path: '/login', status: 'anonymous' })

    await signInWithPassword(user)

    await waitFor(() => expect(screen.queryByText(WARNING)).not.toBeInTheDocument(), SETTLE)
  })

  it('a forced password change outranks the warning', async () => {
    server.use(
      http.post('/api/auth/login', () => HttpResponse.json({
        requiresPasswordChange: true,
        requires2Fa: false,
        challengeToken: null,
        user: null,
        lowBackupCodes: true,
      })),
    )
    const user = setupUser()
    await renderApp({ path: '/login', status: 'anonymous' })

    await signInWithPassword(user)

    expect(await screen.findByText(/choose your own password/i, {}, SETTLE)).toBeInTheDocument()
    expect(screen.queryByText(WARNING)).not.toBeInTheDocument()
  })

  it('hands the fresh codes to the acknowledgement-gated sheet', async () => {
    server.use(
      http.post('/api/auth/login', () => HttpResponse.json(signedIn(true))),
      http.post('/api/users/me/step-up/begin', () =>
        HttpResponse.json({ challengeToken: 'tok', availableMethods: ['backup_code'] })),
      http.post('/api/users/me/step-up/verify', () =>
        HttpResponse.json({ stepUpToken: 'step-up-token', expiresAt: '2026-08-12T10:00:00Z' })),
      http.post('/api/users/me/2fa/backup-codes/regenerate', () =>
        HttpResponse.json({ backupCodes: ['NEW01-AAAAA', 'NEW02-BBBBB'] })),
    )
    const user = setupUser()
    await renderApp({ path: '/login', status: 'anonymous' })

    await signInWithPassword(user)
    await user.click(await screen.findByRole('button', { name: /generate new codes/i }, SETTLE))
    await user.type(await screen.findByLabelText(/current password/i, undefined, SETTLE), 'pw')
    await user.click(screen.getByRole('button', { name: /^continue$/i }))
    await user.type(await screen.findByLabelText(/^backup code$/i, undefined, SETTLE), 'OLD01-AAAAA')
    await user.click(screen.getByRole('button', { name: /^confirm$/i }))

    expect(await screen.findByText('NEW01-AAAAA', {}, SETTLE)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^done$/i })).toBeDisabled()
  })

  it('retries a wrong password on the same proof, spending no second backup code', async () => {
    let verifyCalls = 0
    let regenerateCalls = 0
    server.use(
      http.post('/api/auth/login', () => HttpResponse.json(signedIn(true))),
      http.post('/api/users/me/step-up/begin', () =>
        HttpResponse.json({ challengeToken: 'tok', availableMethods: ['backup_code'] })),
      http.post('/api/users/me/step-up/verify', () => {
        verifyCalls += 1
        return HttpResponse.json({ stepUpToken: 'step-up-token', expiresAt: '2026-08-12T10:00:00Z' })
      }),
      http.post('/api/users/me/2fa/backup-codes/regenerate', () => {
        regenerateCalls += 1
        return regenerateCalls === 1
          ? HttpResponse.json({ title: 'Unauthorized', detail: 'Invalid password', status: 401 }, { status: 401 })
          : HttpResponse.json({ backupCodes: ['NEW01-AAAAA'] })
      }),
    )
    const user = setupUser()
    await renderApp({ path: '/login', status: 'anonymous' })

    await signInWithPassword(user)
    await user.click(await screen.findByRole('button', { name: /generate new codes/i }, SETTLE))
    await user.type(await screen.findByLabelText(/current password/i, undefined, SETTLE), 'wrong')
    await user.click(screen.getByRole('button', { name: /^continue$/i }))
    await user.type(await screen.findByLabelText(/^backup code$/i, undefined, SETTLE), 'OLD01-AAAAA')
    await user.click(screen.getByRole('button', { name: /^confirm$/i }))

    expect(await screen.findByText(/will not use another backup code/i, {}, SETTLE)).toBeInTheDocument()

    await user.clear(screen.getByLabelText(/current password/i))
    await user.type(screen.getByLabelText(/current password/i), 'pw')
    await user.click(screen.getByRole('button', { name: /^continue$/i }))

    expect(await screen.findByText('NEW01-AAAAA', {}, SETTLE)).toBeInTheDocument()
    expect(verifyCalls).toBe(1)
    expect(regenerateCalls).toBe(2)
  })
})
