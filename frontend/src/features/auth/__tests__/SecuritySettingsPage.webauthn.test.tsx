import { fireEvent, screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { setupUser } from '../../../test/userEvent'
import { describe, expect, it, vi } from 'vitest'
import { render } from '../../../test/render'
import { buildUser } from '../../../test/fixtures'
import { server } from '../../../test/server'
import { answerStepUpCeremony, serveStepUpCeremony } from '../../../test/stepUp'
import { useAuthStore } from '../authStore'
import { SecuritySettingsPage } from '../SecuritySettingsPage'

function stepUpSucceeds() {
  return [
    http.post('/api/users/me/step-up/begin', () =>
      HttpResponse.json({ challengeToken: 'tok', availableMethods: ['backup_code'] })),
    http.post('/api/users/me/step-up/verify', () =>
      HttpResponse.json({ stepUpToken: 'step-up-token', expiresAt: '2026-08-12T10:00:00Z' })),
  ]
}

async function completeStepUp(user: ReturnType<typeof setupUser>) {
  await user.type(await screen.findByLabelText(/^backup code$/i, undefined, { timeout: 8000 }), 'OLD01-AAAAA')
  await user.click(screen.getByRole('button', { name: /^confirm$/i }))
}

const MOCK_CREDENTIALS = [
  {
    id: '11111111-1111-1111-1111-111111111111',
    friendlyName: 'YubiKey 5 Work',
    transports: ['usb', 'nfc'],
    createdAt: '2026-05-01T10:00:00Z',
    lastUsedAt: '2026-05-20T09:00:00Z',
    aaGuid: 'ffffffff-ffff-ffff-ffff-ffffffffffff',
  },
  {
    id: '22222222-2222-2222-2222-222222222222',
    friendlyName: 'Touch ID MacBook',
    transports: ['internal'],
    createdAt: '2026-05-10T12:00:00Z',
    lastUsedAt: null,
    aaGuid: null,
  },
]

const MOCK_2FA_STATUS = {
  enrolled: false,
  confirmed: false,
  confirmedAt: null,
  lastUsedAt: null,
  remainingBackupCodes: 0,
}

describe('SecuritySettingsPage — WebAuthn tab', () => {
  it('switches to Security keys tab when clicked', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(MOCK_2FA_STATUS)),
      http.get('/api/users/me/2fa/webauthn/credentials', () => HttpResponse.json([])),
    )

    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('tab', { name: /security keys/i }))

    expect(await screen.findByText(/security keys \(webauthn\)/i)).toBeInTheDocument()
  })

  it('shows empty state when no credentials are registered', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(MOCK_2FA_STATUS)),
      http.get('/api/users/me/2fa/webauthn/credentials', () => HttpResponse.json([])),
    )

    render(<SecuritySettingsPage />)
    await user.click(await screen.findByRole('tab', { name: /security keys/i }))

    expect(await screen.findByText(/no security keys registered yet/i)).toBeInTheDocument()
  })

  it('renders credential list with name, transport chips, and dates', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(MOCK_2FA_STATUS)),
      http.get('/api/users/me/2fa/webauthn/credentials', () => HttpResponse.json(MOCK_CREDENTIALS)),
    )

    render(<SecuritySettingsPage />)
    await user.click(await screen.findByRole('tab', { name: /security keys/i }))

    expect(await screen.findByText('YubiKey 5 Work')).toBeInTheDocument()
    expect(screen.getByText('Touch ID MacBook')).toBeInTheDocument()

    expect(screen.getByText('usb')).toBeInTheDocument()
    expect(screen.getByText('nfc')).toBeInTheDocument()
    expect(screen.getByText('internal')).toBeInTheDocument()
  })

  it('shows "Add security key" button in the security keys tab', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(MOCK_2FA_STATUS)),
      http.get('/api/users/me/2fa/webauthn/credentials', () => HttpResponse.json([])),
    )

    render(<SecuritySettingsPage />)
    await user.click(await screen.findByRole('tab', { name: /security keys/i }))

    expect(await screen.findByRole('button', { name: /add security key/i })).toBeInTheDocument()
  })

  it('shows error when credential list fetch fails', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(MOCK_2FA_STATUS)),
      http.get('/api/users/me/2fa/webauthn/credentials', () =>
        HttpResponse.json({ title: 'Internal Server Error', status: 500 }, { status: 500 }),
      ),
    )

    render(<SecuritySettingsPage />)
    await user.click(await screen.findByRole('tab', { name: /security keys/i }))

    expect(await screen.findByText(/failed to load registered security keys/i)).toBeInTheDocument()
  })

  it('opens rename dialog with current name pre-filled when rename button is clicked', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(MOCK_2FA_STATUS)),
      http.get('/api/users/me/2fa/webauthn/credentials', () => HttpResponse.json(MOCK_CREDENTIALS)),
    )

    render(<SecuritySettingsPage />)
    await user.click(await screen.findByRole('tab', { name: /security keys/i }))
    await screen.findByText('YubiKey 5 Work')

    await user.click(screen.getByRole('button', { name: /rename yubike/i }))

    expect(await screen.findByDisplayValue('YubiKey 5 Work')).toBeInTheDocument()
  })

  it('submits PATCH request when rename is confirmed', async () => {
    const user = setupUser()
    const renameSpy = vi.fn(() => HttpResponse.json({
      ...MOCK_CREDENTIALS[0],
      friendlyName: 'YubiKey Home',
    }))

    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(MOCK_2FA_STATUS)),
      http.get('/api/users/me/2fa/webauthn/credentials', () => HttpResponse.json(MOCK_CREDENTIALS)),
      http.patch(`/api/users/me/2fa/webauthn/credentials/${MOCK_CREDENTIALS[0].id}`, renameSpy),
    )

    render(<SecuritySettingsPage />)
    await user.click(await screen.findByRole('tab', { name: /security keys/i }))
    await screen.findByText('YubiKey 5 Work')

    await user.click(screen.getByRole('button', { name: /rename yubike/i }))

    const nameInput = await screen.findByDisplayValue('YubiKey 5 Work')
    await user.clear(nameInput)
    await user.type(nameInput, 'YubiKey Home')
    await user.click(screen.getByRole('button', { name: /^save$/i }))

    await waitFor(() => expect(renameSpy).toHaveBeenCalledOnce())
  })

  it('opens revoke dialog with password field when revoke button is clicked', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(MOCK_2FA_STATUS)),
      http.get('/api/users/me/2fa/webauthn/credentials', () => HttpResponse.json(MOCK_CREDENTIALS)),
    )

    render(<SecuritySettingsPage />)
    await user.click(await screen.findByRole('tab', { name: /security keys/i }))
    await screen.findByText('YubiKey 5 Work')

    await user.click(screen.getByRole('button', { name: /revoke yubike/i }))

    expect(await screen.findByLabelText(/current password/i)).toBeInTheDocument()
  })

  it('shows error when revoke fails with wrong password', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(MOCK_2FA_STATUS)),
      http.get('/api/users/me/2fa/webauthn/credentials', () => HttpResponse.json(MOCK_CREDENTIALS)),
      ...stepUpSucceeds(),
      http.delete(
        `/api/users/me/2fa/webauthn/credentials/${MOCK_CREDENTIALS[0].id}`,
        () => HttpResponse.json({ title: 'Unauthorized', detail: 'Invalid password', status: 401 }, { status: 401 }),
      ),
    )

    render(<SecuritySettingsPage />)
    await user.click(await screen.findByRole('tab', { name: /security keys/i }))
    await screen.findByText('YubiKey 5 Work')

    await user.click(screen.getByRole('button', { name: /revoke yubike/i }))
    await user.type(await screen.findByLabelText(/current password/i), 'wrongpassword')
    await user.click(screen.getByRole('button', { name: /^revoke$/i }))
    await completeStepUp(user)

    expect(await screen.findByText(/will not use another backup code/i, {}, { timeout: 8000 }))
      .toBeInTheDocument()
  })

  it('closes revoke dialog and refreshes list on successful revoke', async () => {
    const user = setupUser()
    let getCallCount = 0
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(MOCK_2FA_STATUS)),
      http.get('/api/users/me/2fa/webauthn/credentials', () => {
        getCallCount++
        return HttpResponse.json(getCallCount > 1 ? [MOCK_CREDENTIALS[1]] : MOCK_CREDENTIALS)
      }),
      ...stepUpSucceeds(),
      http.delete(
        `/api/users/me/2fa/webauthn/credentials/${MOCK_CREDENTIALS[0].id}`,
        () => new HttpResponse(null, { status: 204 }),
      ),
    )

    render(<SecuritySettingsPage />)
    await user.click(await screen.findByRole('tab', { name: /security keys/i }))
    await screen.findByText('YubiKey 5 Work')

    await user.click(screen.getByRole('button', { name: /revoke yubike/i }))
    await user.type(await screen.findByLabelText(/current password/i), 'correctpassword')
    await user.click(screen.getByRole('button', { name: /^revoke$/i }))
    await completeStepUp(user)

    await waitFor(() => {
      expect(screen.queryByLabelText(/current password/i)).not.toBeInTheDocument()
    }, { timeout: 8000 })
  })
})

describe('SecuritySettingsPage — WebAuthn is not configured on this server', () => {
  function signIn(permissions: string[]) {
    useAuthStore.setState({ status: 'authenticated', user: buildUser(permissions) })
  }

  const NOT_CONFIGURED_BODY = {
    title: 'Service Unavailable',
    status: 503,
    detail: 'webauthn_not_configured',
  }

  function notConfiguredList() {
    return http.get('/api/users/me/2fa/webauthn/credentials', () =>
      HttpResponse.json(NOT_CONFIGURED_BODY, { status: 503 }),
    )
  }

  async function openSecurityKeysTab() {
    const user = setupUser()
    render(<SecuritySettingsPage />)
    await user.click(await screen.findByRole('tab', { name: /security keys/i }))
    return user
  }

  it('tells an ordinary user the operator has not enabled security keys, not that something failed', async () => {
    signIn(['devices.view'])
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(MOCK_2FA_STATUS)),
      notConfiguredList(),
    )

    await openSecurityKeysTab()

    expect(await screen.findByText(/security keys are not enabled on this server/i)).toBeInTheDocument()
    expect(screen.getByText(/whoever operates this reeve server/i)).toBeInTheDocument()
    expect(screen.queryByText(/failed to load registered security keys/i)).not.toBeInTheDocument()
    expect(screen.queryByText(/Authentication__WebAuthn__RpId/)).not.toBeInTheDocument()
    expect(screen.queryByText(/webauthn_not_configured/)).not.toBeInTheDocument()
  })

  it('gives an operator the exact settings that switch security keys on', async () => {
    signIn(['home.manage'])
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(MOCK_2FA_STATUS)),
      notConfiguredList(),
    )

    await openSecurityKeysTab()

    expect(await screen.findByText(/security keys are not enabled on this server/i)).toBeInTheDocument()
    expect(screen.getByText(/Authentication__WebAuthn__RpId/)).toBeInTheDocument()
    expect(screen.getByText(/Authentication__WebAuthn__RpName/)).toBeInTheDocument()
    expect(screen.queryByText(/whoever operates this reeve server/i)).not.toBeInTheDocument()
  })

  it('withdraws "Add security key" instead of leaving a button that can only 503', async () => {
    signIn(['home.manage'])
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(MOCK_2FA_STATUS)),
      notConfiguredList(),
    )

    await openSecurityKeysTab()
    await screen.findByText(/security keys are not enabled on this server/i)

    const addButton = screen.getByRole('button', { name: /add security key/i })
    expect(addButton).toBeDisabled()

    fireEvent.click(addButton)
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
  })

  it('still reports a genuine failure as a failure', async () => {
    signIn(['home.manage'])
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(MOCK_2FA_STATUS)),
      http.get('/api/users/me/2fa/webauthn/credentials', () =>
        HttpResponse.json({ title: 'Internal Server Error', status: 500 }, { status: 500 }),
      ),
    )

    await openSecurityKeysTab()

    expect(await screen.findByText(/failed to load registered security keys/i)).toBeInTheDocument()
    expect(screen.queryByText(/security keys are not enabled on this server/i)).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: /add security key/i })).toBeEnabled()
  })

  it('does not read an infrastructure 503 as "the operator never enabled this"', async () => {
    signIn(['home.manage'])
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(MOCK_2FA_STATUS)),
      http.get('/api/users/me/2fa/webauthn/credentials', () =>
        HttpResponse.json({ title: 'Service Unavailable', status: 503 }, { status: 503 }),
      ),
    )

    await openSecurityKeysTab()

    expect(await screen.findByText(/failed to load registered security keys/i)).toBeInTheDocument()
    expect(screen.queryByText(/security keys are not enabled on this server/i)).not.toBeInTheDocument()
  })

  it('explains an unconfigured server when the ENROLMENT door is the one that 503s', async () => {
    signIn(['home.manage'])
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(MOCK_2FA_STATUS)),
      http.get('/api/users/me/2fa/webauthn/credentials', () => HttpResponse.json([])),
      http.post('/api/users/me/2fa/webauthn/begin-enrollment', () =>
        HttpResponse.json(NOT_CONFIGURED_BODY, { status: 503 }),
      ),
    )
    serveStepUpCeremony()

    const user = await openSecurityKeysTab()
    await screen.findByText(/no security keys registered yet/i)

    await user.click(screen.getByRole('button', { name: /add security key/i }))
    await answerStepUpCeremony(user)

    const dialog = await screen.findByRole('dialog', {}, { timeout: 8000 })
    await user.type(within(dialog).getByLabelText(/friendly name/i), 'Pixel 8')
    await user.click(within(dialog).getByRole('button', { name: /add security key/i }))

    expect(await screen.findByText(/security keys are not enabled on this server/i)).toBeInTheDocument()
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(screen.queryByText(/webauthn_not_configured/)).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: /add security key/i })).toBeDisabled()
    expect(screen.queryByText(/no security keys registered yet/i)).not.toBeInTheDocument()
  })
})
