import { screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { setupUser } from '../../test/userEvent'
import { beforeEach, describe, expect, it } from 'vitest'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { answerStepUpCeremony, serveStepUpCeremony } from '../../test/stepUp'
import { buildUser } from '../../test/fixtures'
import { SecuritySettingsPage } from './SecuritySettingsPage'
import { useAuthStore } from './authStore'

const mockStatusNotEnrolled = {
  enrolled: false,
  confirmed: false,
  confirmedAt: null,
  lastUsedAt: null,
  remainingBackupCodes: 0,
}

const mockStatusEnrolled = {
  enrolled: true,
  confirmed: true,
  confirmedAt: '2026-05-21T10:00:00Z',
  lastUsedAt: null,
  remainingBackupCodes: 10,
}

const mockEnrollResponse = {
  secret: 'JBSWY3DPEHPK3PXP',
  qrCodeUrl: 'otpauth://totp/Reeve:test@example.com?secret=JBSWY3DPEHPK3PXP&issuer=Reeve',
  backupCodes: [
    'ABCDE-FGHIJ',
    'KLMNP-QRSTU',
    'VWXYZ-23456',
    '789AB-CDEFG',
    'HIJKL-MNPQR',
    'STUVW-XYZ23',
    '45678-9ABCD',
    'EFGHI-JKLMN',
    'PQRST-UVWXY',
    'Z2345-6789A',
  ],
}

describe('SecuritySettingsPage', () => {
  beforeEach(() => {
    server.use(
      http.get('/api/users/me/2fa/webauthn/credentials', () => HttpResponse.json([])),
    )
    serveStepUpCeremony()
  })

  it('shows loading state while fetching 2FA status', () => {
    server.use(
      http.get('/api/users/me/2fa/status', () =>
        new Promise(() => {
        }),
      ),
    )

    render(<SecuritySettingsPage />)

    expect(document.querySelector('[role="progressbar"]') ?? document.querySelector('svg')).toBeTruthy()
  })

  it('shows "Two-Factor Authentication (TOTP)" heading in the authenticator tab', async () => {
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(mockStatusNotEnrolled)),
    )

    render(<SecuritySettingsPage />)

    expect(await screen.findByText('Two-factor authentication (TOTP)')).toBeInTheDocument()
  })

  it('shows not-enrolled info and Enroll 2FA button when status is not enrolled', async () => {
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(mockStatusNotEnrolled)),
    )

    render(<SecuritySettingsPage />)

    expect(await screen.findByRole('button', { name: /enroll 2fa/i })).toBeInTheDocument()
    expect(
      screen.getByText(/two-factor sign-in is off\. your password alone signs you in/i),
    ).toBeInTheDocument()
    expect(screen.getByText(/no authenticator app is set up/i)).toBeInTheDocument()
  })

  it('shows enrolled status and Disable 2FA button when 2FA is confirmed', async () => {
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(mockStatusEnrolled)),
    )

    render(<SecuritySettingsPage />)

    expect(await screen.findByRole('button', { name: /disable 2fa/i })).toBeInTheDocument()
    expect(screen.getByText(/an authenticator app is set up/i)).toBeInTheDocument()
    expect(screen.getByText(/10 backup codes left/i)).toBeInTheDocument()
  })

  it('opens enrollment dialog with QR code when Enroll 2FA is clicked', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(mockStatusNotEnrolled)),
      http.post('/api/users/me/2fa/enroll', () => HttpResponse.json(mockEnrollResponse)),
    )

    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /enroll 2fa/i }))
    await answerStepUpCeremony(user)

    expect(await screen.findByText(/set up two-factor authentication/i)).toBeInTheDocument()
    expect(document.querySelector('svg')).toBeTruthy()
  })

  it('shows the secret in monospace in the enrollment dialog', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(mockStatusNotEnrolled)),
      http.post('/api/users/me/2fa/enroll', () => HttpResponse.json(mockEnrollResponse)),
    )

    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /enroll 2fa/i }))
    await answerStepUpCeremony(user)

    expect(await screen.findByText(mockEnrollResponse.secret)).toBeInTheDocument()
  })

  it('advances to verification step when Next: Verify Code is clicked', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(mockStatusNotEnrolled)),
      http.post('/api/users/me/2fa/enroll', () => HttpResponse.json(mockEnrollResponse)),
    )

    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /enroll 2fa/i }))
    await answerStepUpCeremony(user)
    await screen.findByText(mockEnrollResponse.secret)

    await user.click(await screen.findByRole('button', { name: /next: verify code/i }))

    expect(await screen.findByLabelText(/verification code/i)).toBeInTheDocument()
  })

  it('advances to backup-codes step after successful code verification', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(mockStatusNotEnrolled)),
      http.post('/api/users/me/2fa/enroll', () => HttpResponse.json(mockEnrollResponse)),
      http.post('/api/users/me/2fa/verify-enrollment', () => new HttpResponse(null, { status: 204 })),
    )

    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /enroll 2fa/i }))
    await answerStepUpCeremony(user)
    await screen.findByText(mockEnrollResponse.secret)
    await user.click(await screen.findByRole('button', { name: /next: verify code/i }))

    const codeInput = await screen.findByLabelText(/verification code/i)
    await user.type(codeInput, '123456')
    await user.click(screen.getByRole('button', { name: /verify/i }))

    await waitFor(() => {
      expect(screen.getByText(/save these backup codes/i)).toBeInTheDocument()
    })

    for (const code of mockEnrollResponse.backupCodes) {
      expect(screen.getByText(code)).toBeInTheDocument()
    }
  })

  it('shows error message when enrollment verification fails', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(mockStatusNotEnrolled)),
      http.post('/api/users/me/2fa/enroll', () => HttpResponse.json(mockEnrollResponse)),
      http.post('/api/users/me/2fa/verify-enrollment', () =>
        HttpResponse.json({ title: 'Bad Request', detail: 'enrollment_unconfirmed', status: 400 }, { status: 400 }),
      ),
    )

    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /enroll 2fa/i }))
    await answerStepUpCeremony(user)
    await screen.findByText(mockEnrollResponse.secret)
    await user.click(await screen.findByRole('button', { name: /next: verify code/i }))

    const codeInput = await screen.findByLabelText(/verification code/i)
    await user.type(codeInput, '999999')
    await user.click(screen.getByRole('button', { name: /verify/i }))

    await waitFor(() => {
      expect(screen.getByText(/invalid code/i)).toBeInTheDocument()
    })
  })

  it('treats a 409 on verify-enrollment as success and advances to the backup codes', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(mockStatusNotEnrolled)),
      http.post('/api/users/me/2fa/enroll', () => HttpResponse.json(mockEnrollResponse)),
      http.post('/api/users/me/2fa/verify-enrollment', () =>
        HttpResponse.json(
          { title: 'Conflict', detail: 'TOTP 2FA is already enrolled. Disable it first before re-enrolling.', status: 409 },
          { status: 409 },
        ),
      ),
    )

    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /enroll 2fa/i }))
    await answerStepUpCeremony(user)
    await screen.findByText(mockEnrollResponse.secret)
    await user.click(await screen.findByRole('button', { name: /next: verify code/i }))

    const codeInput = await screen.findByLabelText(/verification code/i)
    await user.type(codeInput, '123456')
    await user.click(screen.getByRole('button', { name: /verify/i }))

    await waitFor(() => {
      expect(screen.getByText(/save these backup codes/i)).toBeInTheDocument()
    })

    for (const code of mockEnrollResponse.backupCodes) {
      expect(screen.getByText(code)).toBeInTheDocument()
    }

    expect(screen.queryByText(/invalid code/i)).not.toBeInTheDocument()
  })

  it('Done button is disabled until "I have saved these backup codes" checkbox is ticked', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(mockStatusNotEnrolled)),
      http.post('/api/users/me/2fa/enroll', () => HttpResponse.json(mockEnrollResponse)),
      http.post('/api/users/me/2fa/verify-enrollment', () => new HttpResponse(null, { status: 204 })),
    )

    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /enroll 2fa/i }))
    await answerStepUpCeremony(user)
    await screen.findByText(mockEnrollResponse.secret)
    await user.click(await screen.findByRole('button', { name: /next: verify code/i }))
    const codeInput = await screen.findByLabelText(/verification code/i)
    await user.type(codeInput, '123456')
    await user.click(screen.getByRole('button', { name: /verify/i }))

    await waitFor(() => {
      expect(screen.getByText(/save these backup codes/i)).toBeInTheDocument()
    })

    const doneButton = screen.getByRole('button', { name: /done/i })
    expect(doneButton).toBeDisabled()

    const checkbox = screen.getByRole('checkbox', { name: /i have saved these backup codes/i })
    await user.click(checkbox)

    expect(doneButton).not.toBeDisabled()
  })

  it('clicking Done while checkbox is ticked closes the dialog', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(mockStatusNotEnrolled)),
      http.post('/api/users/me/2fa/enroll', () => HttpResponse.json(mockEnrollResponse)),
      http.post('/api/users/me/2fa/verify-enrollment', () => new HttpResponse(null, { status: 204 })),
    )

    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /enroll 2fa/i }))
    await answerStepUpCeremony(user)
    await screen.findByText(mockEnrollResponse.secret)
    await user.click(await screen.findByRole('button', { name: /next: verify code/i }))
    const codeInput = await screen.findByLabelText(/verification code/i)
    await user.type(codeInput, '123456')
    await user.click(screen.getByRole('button', { name: /verify/i }))
    await waitFor(() => {
      expect(screen.getByText(/save these backup codes/i)).toBeInTheDocument()
    })

    const checkbox = screen.getByRole('checkbox', { name: /i have saved these backup codes/i })
    await user.click(checkbox)

    const doneButton = screen.getByRole('button', { name: /done/i })
    await user.click(doneButton)

    await waitFor(() => {
      expect(screen.queryByText(/save these backup codes/i)).not.toBeInTheDocument()
    })
  })

  it('shows disable 2FA dialog when Disable 2FA button is clicked', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(mockStatusEnrolled)),
    )

    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /disable 2fa/i }))

    expect(await screen.findByText(/disable two-factor authentication/i)).toBeInTheDocument()
    expect(screen.getByLabelText(/current password/i)).toBeInTheDocument()
  })

  it('shows error when disable fails with wrong password', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(mockStatusEnrolled)),
      http.post('/api/users/me/step-up/begin', () =>
        HttpResponse.json({ challengeToken: 'tok', availableMethods: ['backup_code'] })),
      http.post('/api/users/me/step-up/verify', () =>
        HttpResponse.json({ stepUpToken: 'step-up-token', expiresAt: '2026-08-12T10:00:00Z' })),
      http.delete('/api/users/me/2fa', () =>
        HttpResponse.json({ title: 'Unauthorized', detail: 'Invalid password', status: 401 }, { status: 401 }),
      ),
    )

    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /disable 2fa/i }))
    await user.type(await screen.findByLabelText(/current password/i), 'wrongpassword')
    await user.click(screen.getByRole('button', { name: /^disable 2fa$/i }))
    await user.type(await screen.findByLabelText(/^backup code$/i, undefined, { timeout: 8000 }), 'OLD01-AAAAA')
    await user.click(screen.getByRole('button', { name: /^confirm$/i }))

    await waitFor(() => {
      expect(screen.getByText(/will not use another backup code/i)).toBeInTheDocument()
    }, { timeout: 8000 })
  })

  it('shows already-enrolled error when enroll returns 409', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(mockStatusNotEnrolled)),
      http.post('/api/users/me/2fa/enroll', () =>
        HttpResponse.json(
          { title: 'Conflict', detail: 'TOTP 2FA is already enrolled.', status: 409 },
          { status: 409 },
        ),
      ),
    )

    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /enroll 2fa/i }))
    await answerStepUpCeremony(user)

    await waitFor(() => {
      expect(screen.getByText(/already enrolled/i)).toBeInTheDocument()
    })
  })
  it('keeps the status visible and disables the write controls with the notice while account self-service is off', async () => {
    const user = setupUser()
    useAuthStore.setState({
      user: buildUser(['home.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], accountSelfService: false }),
      status: 'authenticated',
    })
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(mockStatusEnrolled)),
      http.get('/api/users/me/2fa/webauthn/credentials', () => HttpResponse.json([
        { id: '11111111-1111-4111-8111-111111111111', friendlyName: 'Desk key', transports: [], createdAt: '2026-05-21T10:00:00Z', lastUsedAt: null },
      ])),
    )

    render(<SecuritySettingsPage />)

    expect(await screen.findByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
    expect(await screen.findByRole('button', { name: /generate new codes/i })).toBeDisabled()
    await user.click(screen.getByRole('tab', { name: 'Change password' }))
    expect(await screen.findByRole('button', { name: 'Change password' })).toBeDisabled()
    await user.click(screen.getByRole('tab', { name: /authenticator app/i }))
    expect(await screen.findByRole('button', { name: /disable 2fa/i })).toBeDisabled()
    await user.click(screen.getByRole('tab', { name: /security keys/i }))
    expect(await screen.findByText('Desk key')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Add security key' })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Rename Desk key' })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Revoke Desk key' })).toBeDisabled()
  })

  it('keeps the tab the status first chose when the status changes', async () => {
    server.use(
      http.get('/api/users/me/2fa/status', () =>
        HttpResponse.json({ ...mockStatusNotEnrolled, twoFactorEnabled: true, activePasskeys: 1 })),
    )
    render(<SecuritySettingsPage />)
    expect(await screen.findByRole('tab', { name: /security keys/i, selected: true })).toBeInTheDocument()

    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(mockStatusNotEnrolled)),
    )
    await queryClient.invalidateQueries({ queryKey: queryKeys.auth.twoFaStatus })

    expect(await screen.findByText(/two-factor sign-in is off/i)).toBeInTheDocument()
    expect(screen.getByRole('tab', { name: /security keys/i, selected: true })).toBeInTheDocument()
  })
})
