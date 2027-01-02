import { fireEvent, screen, render, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { testIds } from '../../test/fixtures'
import { server } from '../../test/server'

import { UserEditPage } from './UserEditPage'
import { ThemeProvider } from '@mui/material/styles'
import { QueryClientProvider } from '@tanstack/react-query'
import { theme } from '../../lib/theme'
import { queryClient } from '../../lib/queryClient'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import { useAuthStore } from '../auth/authStore'
import type { CurrentUser, PersonalAccessToken } from '../../contracts/generated/identity'
import { changesFrom } from '../../test/changes'

const activeToken: PersonalAccessToken = {
  id: 'ffffffff-ffff-4fff-8fff-ffffffffffff',
  name: 'ci-token',
  prefix: 'pat_ABCD',
  createdAtUtc: '2026-01-01T00:00:00Z',
  lastUsedAtUtc: null,
  expiresAtUtc: null,
  revokedAtUtc: null,
}

const revokedToken: PersonalAccessToken = {
  id: 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeef',
  name: 'old-token',
  prefix: 'pat_XYZW',
  createdAtUtc: '2025-12-01T00:00:00Z',
  lastUsedAtUtc: '2026-01-10T12:00:00Z',
  expiresAtUtc: null,
  revokedAtUtc: '2026-01-15T08:00:00Z',
}

function setupAdminTokenHandlers(tokens: PersonalAccessToken[] = [activeToken]) {
  server.use(
    http.get(`/api/admin/users/${testIds.alexUser}/tokens`, () => HttpResponse.json(tokens)),
    http.delete(`/api/admin/users/${testIds.alexUser}/tokens/${activeToken.id}`, () =>
      new HttpResponse(null, { status: 204 }),
    ),
    http.delete(`/api/admin/users/${testIds.alexUser}/tokens`, () =>
      new HttpResponse(null, { status: 204 }),
    ),
  )
}

function renderUserEditPage(userId = testIds.alexUser, userPermissions = ['users.manage'], features?: CurrentUser['features']) {
  useAuthStore.setState({
    user: {
      id: testIds.adminUser,
      userName: 'admin',
      displayName: 'Admin',
      email: 'admin@example.com',
      mustChangePassword: false,
      roles: ['Administrator'],
      permissions: userPermissions,
      ...(features ? { features } : {}),
    },
    status: 'authenticated',
  })

  return render(
    <ThemeProvider theme={theme}>
      <QueryClientProvider client={queryClient}>
        <MemoryRouter initialEntries={[`/app/admin/users/${userId}`]}>
          <Routes>
            <Route path="/app/admin/users/:userId" element={<UserEditPage />} />
            <Route path="/app/admin/users" element={<div>Users List Page</div>} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </ThemeProvider>
  )
}

describe('UserEditPage', () => {
  it('renders user profile details', async () => {
    renderUserEditPage()

    expect(await screen.findByText(/edit user: alex member/i)).toBeInTheDocument()
    expect(screen.getByLabelText(/display name/i)).toHaveValue('Alex Member')
    expect(screen.getByLabelText(/email/i)).toHaveValue('alex@example.com')
    expect(screen.getByLabelText(/status/i)).toHaveTextContent('Active')
  })

  it('updates user profile', async () => {
    const user = setupUser()
    renderUserEditPage()

    const nameInput = await screen.findByLabelText(/display name/i)
    await user.clear(nameInput)
    await user.type(nameInput, 'Alex Updated')

    await changesFrom()('User')
    await user.click(screen.getByRole('button', { name: /save profile/i }))

    await waitFor(() => {
      expect(screen.getByText(/edit user: alex updated/i)).toBeInTheDocument()
    })
  })

  it('updates user roles', async () => {
    const user = setupUser()
    renderUserEditPage()

    const observerCheckbox = await screen.findByRole('checkbox', { name: /observer/i })
    await user.click(observerCheckbox)

    await changesFrom()('User')
    await waitFor(() => {
      expect(observerCheckbox).toBeChecked()
    })
  })

  it('updates device access overrides', async () => {
    const user = setupUser()
    renderUserEditPage()

    const kitchenLightSelect = await screen.findByLabelText(/access override for kitchen light/i)
    await user.selectOptions(kitchenLightSelect, 'Hidden')

    await changesFrom()('Access', [testIds.alexUser])
    await waitFor(() => {
      expect(kitchenLightSelect).toHaveValue('Hidden')
    })
  })

  it('revokes and re-grants scene access', async () => {
    const user = setupUser()
    renderUserEditPage()

    const relaxSelect = await screen.findByLabelText(/scene access for relax/i)
    expect(relaxSelect).toHaveValue('none')
    await user.selectOptions(relaxSelect, 'Hidden')
    await changesFrom()('Access', [testIds.alexUser])
    await waitFor(() => {
      expect(relaxSelect).toHaveValue('Hidden')
    })

    const bedtimeSelect = await screen.findByLabelText(/scene access for bedtime/i)
    expect(bedtimeSelect).toHaveValue('Hidden')
    await user.selectOptions(bedtimeSelect, 'none')
    await changesFrom()('Access', [testIds.alexUser])
    await waitFor(() => {
      expect(bedtimeSelect).toHaveValue('none')
    })
  })

  it('keeps the user visible and disables every write control with the notice while user management is switched off', async () => {
    setupAdminTokenHandlers()
    renderUserEditPage(testIds.alexUser, ['users.manage'], { matterBridge: true, managedFeatures: [], userManagement: false })

    await screen.findByText(/admin oversight/i)

    expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /save profile/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /^clear 2fa$/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /clear all webauthn credentials/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /revoke all/i })).toBeDisabled()
    expect(await screen.findByRole('button', { name: /revoke ci-token/i })).toBeDisabled()
    screen.getAllByRole('checkbox').forEach((checkbox) => expect(checkbox).toBeDisabled())
  })

  it('shows restriction message when permissions are missing', async () => {
    renderUserEditPage(testIds.alexUser, [])

    expect(await screen.findByText(/user management is restricted/i)).toBeInTheDocument()
  })

  it('shows error when user is not found', async () => {
    renderUserEditPage('non-existent-user')

    expect(await screen.findByText(/user not found/i)).toBeInTheDocument()
  })

  it('navigates back to users list', async () => {
    const user = setupUser()
    renderUserEditPage()

    await user.click(await screen.findByText(/back to users/i))

    expect(await screen.findByText(/users list page/i)).toBeInTheDocument()
  })

  it('shows loading spinner while data is fetching', () => {
    server.use(
      http.get('/api/admin/users', async () => {
        await new Promise(() => {})
      }),
    )

    renderUserEditPage()

    expect(screen.getByRole('progressbar')).toBeInTheDocument()
  })

  it('shows external identities table when user has linked identities', async () => {
    server.use(
      http.get('/api/admin/users', () =>
        HttpResponse.json([
          {
            id: testIds.alexUser,
            userName: 'alex',
            displayName: 'Alex Member',
            email: 'alex@example.com',
            status: 'Active',
            isBuiltInAdministrator: false,
            hasLocalCredential: true,
            roleIds: [],
            roleNames: ['Household Member'],
            externalIdentityLinks: [
              {
                id: 'aaaabbbb-cccc-4ddd-8eee-ffffaaaabbbb',
                providerName: 'Authentik',
                issuer: 'https://auth.example.com',
                subject: 'sub-user-123',
                linkedAtUtc: '2026-01-15T10:00:00Z',
              },
            ],
          },
        ]),
      ),
    )

    renderUserEditPage()

    expect(await screen.findByText('Authentik')).toBeInTheDocument()
    expect(screen.getByText(/sub-user-123/i)).toBeInTheDocument()
  })

  it('unlinks an external identity after confirmation', async () => {
    const user = setupUser()
    const linkId = 'aaaabbbb-cccc-4ddd-8eee-ffffaaaabbbb'
    let deleted: string | null = null
    const account = {
      id: testIds.alexUser,
      userName: 'alex',
      displayName: 'Alex Member',
      email: 'alex@example.com',
      status: 'Active',
      isBuiltInAdministrator: false,
      hasLocalCredential: true,
      roleIds: [],
      roleNames: ['Household Member'],
      externalIdentityLinks: [
        {
          id: linkId,
          providerName: 'Authentik',
          issuer: 'https://auth.example.com',
          subject: 'sub-user-123',
          linkedAtUtc: '2026-01-15T10:00:00Z',
        },
      ],
    }

    server.use(
      http.get('/api/admin/users', () =>
        HttpResponse.json([deleted ? { ...account, externalIdentityLinks: [] } : account]),
      ),
      http.get(`/api/admin/users/${testIds.alexUser}/sign-in-methods`, () =>
        HttpResponse.json({
          hasPassword: true,
          usableLinks: deleted ? [] : [{ linkId, providerName: 'Authentik' }],
        }),
      ),
      http.delete(`/api/admin/users/${testIds.alexUser}/external-identities/:linkId`, ({ params }) => {
        deleted = String(params.linkId)
        return HttpResponse.json({ ...account, externalIdentityLinks: [] })
      }),
    )

    renderUserEditPage()

    await user.click(await screen.findByRole('button', { name: /unlink authentik identity/i }))
    expect(await screen.findByText(/no longer be able to sign in through/i)).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: /^unlink$/i }))

    await waitFor(() => expect(deleted).toBe(linkId))
    await changesFrom()('User')
    expect(await screen.findByText(/no external identities linked/i)).toBeInTheDocument()
  })

  it('shows "no external identities" message when user has no linked identities', async () => {
    renderUserEditPage()

    expect(await screen.findByText(/no external identities linked/i)).toBeInTheDocument()
  })

  it('shows device access loading spinner while device access is fetching', () => {
    server.use(
      http.get('/api/admin/users/:id/device-access', async () => {
        await new Promise(() => {})
      }),
    )

    renderUserEditPage()

    expect(screen.getAllByRole('progressbar').length).toBeGreaterThanOrEqual(1)
  })

  it('updates user status via form', async () => {
    const user = setupUser()
    renderUserEditPage()

    await screen.findByText(/edit user: alex member/i)

    const saveButton = screen.getByRole('button', { name: /save profile/i })
    await user.click(saveButton)

    await waitFor(() => {
      expect(screen.getByText(/edit user: alex member/i)).toBeInTheDocument()
    })
  })
})

describe('UserEditPage — device time windows', () => {
  function captureSavedWindows() {
    const saved: { dayOfWeek: string; startTime: string; endTime: string }[][] = []
    server.use(
      http.get('/api/admin/users/:id/device-access/:deviceId/time-windows', () => HttpResponse.json([])),
      http.put('/api/admin/users/:id/device-access/:deviceId/time-windows', async ({ request }) => {
        const body = (await request.json()) as { timeWindows: { dayOfWeek: string; startTime: string; endTime: string }[] }
        saved.push(body.timeWindows)
        return HttpResponse.json(body.timeWindows.map((w) => ({ id: crypto.randomUUID(), ...w })))
      }),
    )
    return saved
  }

  async function openDialog() {
    const user = setupUser()
    renderUserEditPage()
    await user.click(await screen.findByRole('button', { name: /configure time windows for kitchen light/i }))
    const dialog = await screen.findByRole('dialog')
    await within(dialog).findByLabelText('Start')
    return { user, dialog }
  }

  it('saves a window that runs past midnight into the next day', async () => {
    const saved = captureSavedWindows()
    const { user, dialog } = await openDialog()

    fireEvent.change(within(dialog).getByLabelText('Start'), { target: { value: '22:00' } })
    fireEvent.change(within(dialog).getByLabelText('End'), { target: { value: '06:00' } })
    await user.click(within(dialog).getByRole('button', { name: 'Add' }))

    expect(within(dialog).getByText('06:00 (next day)')).toBeInTheDocument()
    await user.click(within(dialog).getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(saved).toEqual([[{ dayOfWeek: 'Monday', startTime: '22:00', endTime: '06:00' }]]))
  })

  it('shows the saved window when the dialog is opened again', async () => {
    let stored: { id: string; dayOfWeek: string; startTime: string; endTime: string }[] = []
    server.use(
      http.get('/api/admin/users/:id/device-access/:deviceId/time-windows', () => HttpResponse.json(stored)),
      http.put('/api/admin/users/:id/device-access/:deviceId/time-windows', async ({ request }) => {
        const body = (await request.json()) as { timeWindows: Omit<(typeof stored)[number], 'id'>[] }
        stored = body.timeWindows.map((w) => ({ id: crypto.randomUUID(), ...w }))
        return HttpResponse.json(stored)
      }),
    )
    const { user, dialog } = await openDialog()
    fireEvent.change(within(dialog).getByLabelText('Start'), { target: { value: '07:15' } })
    await user.click(within(dialog).getByRole('button', { name: 'Add' }))
    await user.click(within(dialog).getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())

    await user.click(screen.getByRole('button', { name: /configure time windows for kitchen light/i }))

    expect(await within(await screen.findByRole('dialog')).findByText('07:15')).toBeInTheDocument()
  })

  it('refuses a window whose start equals its end', async () => {
    const saved = captureSavedWindows()
    const { user, dialog } = await openDialog()

    fireEvent.change(within(dialog).getByLabelText('Start'), { target: { value: '09:00' } })
    fireEvent.change(within(dialog).getByLabelText('End'), { target: { value: '09:00' } })
    await user.click(within(dialog).getByRole('button', { name: 'Add' }))

    expect(within(dialog).getByRole('alert')).toHaveTextContent('Start and end time must differ.')
    await user.click(within(dialog).getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(saved).toEqual([[]]))
  })
})

describe('UserEditPage — PAT admin oversight panel', () => {
  it('renders PAT panel with token list for an admin viewing another user', async () => {
    setupAdminTokenHandlers([activeToken])
    renderUserEditPage()

    expect(await screen.findByText(/admin oversight/i)).toBeInTheDocument()

    expect(await screen.findByText('ci-token')).toBeInTheDocument()
    expect(screen.getByText('pat_ABCD')).toBeInTheDocument()

    expect(screen.getAllByText('Active').length).toBeGreaterThanOrEqual(1)
  })

  it('hides PAT panel (shows restriction message) for a non-admin user', async () => {
    renderUserEditPage(testIds.alexUser, [])

    expect(await screen.findByText(/user management is restricted/i)).toBeInTheDocument()
    expect(screen.queryByText(/admin oversight/i)).not.toBeInTheDocument()
  })

  it('shows "Revoke all" button disabled when no active tokens exist', async () => {
    setupAdminTokenHandlers([revokedToken])
    renderUserEditPage()

    await screen.findByText(/admin oversight/i)

    const revokeAllButton = screen.getByRole('button', { name: /revoke all/i })
    expect(revokeAllButton).toBeDisabled()
  })

  it('shows "Revoke all" button enabled when at least one active token exists', async () => {
    setupAdminTokenHandlers([activeToken])
    renderUserEditPage()

    await screen.findByText(/admin oversight/i)

    const revokeAllButton = screen.getByRole('button', { name: /revoke all/i })
    expect(revokeAllButton).toBeEnabled()
  })

  it('shows both active and revoked tokens in the list', async () => {
    setupAdminTokenHandlers([activeToken, revokedToken])
    renderUserEditPage()

    await screen.findByText('ci-token')
    expect(screen.getByText('old-token')).toBeInTheDocument()
    expect(screen.getAllByText('Active').length).toBeGreaterThanOrEqual(1)
    expect(screen.getByText('Revoked')).toBeInTheDocument()
  })

  it('"Revoke all" button opens confirmation dialog and calls revokeAllUserTokens on confirm', async () => {
    const user = setupUser()
    const revokeAllSpy = vi.fn(() => Promise.resolve())

    server.use(
      http.get(`/api/admin/users/${testIds.alexUser}/tokens`, () => HttpResponse.json([activeToken])),
      http.post(`/api/admin/users/${testIds.alexUser}/tokens/revoke-all`, () => {
        revokeAllSpy()
        return HttpResponse.json({ revokedCount: 1 }, { status: 200 })
      }),
    )

    renderUserEditPage()

    await screen.findByText(/admin oversight/i)

    await user.click(screen.getByRole('button', { name: /revoke all/i }))

    expect(await screen.findByText(/revoke all tokens/i)).toBeInTheDocument()

    const confirmButton = screen.getAllByRole('button', { name: /revoke/i })
      .find(b => b.textContent?.toLowerCase().includes('revoke') && !b.textContent?.toLowerCase().includes('cancel'))
    expect(confirmButton).toBeDefined()
    await user.click(confirmButton!)

    await waitFor(() => expect(revokeAllSpy).toHaveBeenCalledOnce())
  })

  it('per-row revoke button is disabled for already-revoked tokens', async () => {
    setupAdminTokenHandlers([revokedToken])
    renderUserEditPage()

    await screen.findByText('old-token')

    const revokeButton = screen.getByRole('button', { name: /revoke old-token/i })
    expect(revokeButton).toBeDisabled()
  })

  it('per-row revoke button triggers single-token revoke API call on confirm', async () => {
    const revokeSpy = vi.fn(() => Promise.resolve())
    const user = setupUser()

    server.use(
      http.get(`/api/admin/users/${testIds.alexUser}/tokens`, () => HttpResponse.json([activeToken])),
      http.delete(`/api/admin/users/${testIds.alexUser}/tokens/${activeToken.id}`, () => {
        revokeSpy()
        return new HttpResponse(null, { status: 204 })
      }),
    )

    renderUserEditPage()

    await screen.findByText('ci-token')

    const revokeButton = screen.getByRole('button', { name: /revoke ci-token/i })
    await user.click(revokeButton)

    expect(await screen.findByText(/revoking ci-token/i)).toBeInTheDocument()

    const confirmButton = screen.getAllByRole('button', { name: /revoke/i })
      .find(b => b.textContent?.trim() === 'Revoke')
    expect(confirmButton).toBeDefined()
    await user.click(confirmButton!)

    await waitFor(() => expect(revokeSpy).toHaveBeenCalledOnce())
  })

  it('shows "no tokens" message when target user has no tokens', async () => {
    server.use(
      http.get(`/api/admin/users/${testIds.alexUser}/tokens`, () => HttpResponse.json([])),
    )
    renderUserEditPage()

    expect(await screen.findByText(/this user has no personal access tokens/i)).toBeInTheDocument()
  })
})

describe('UserEditPage — Clear 2FA admin panel', () => {
  it('leaves your own password, identity links, access and second factors to other administrators', async () => {
    server.use(http.get(`/api/admin/users/${testIds.adminUser}/tokens`, () => HttpResponse.json([])))
    renderUserEditPage(testIds.adminUser)

    expect(await screen.findByText(/this is your own account/i)).toBeInTheDocument()
    expect(screen.queryByLabelText('Password')).not.toBeInTheDocument()
    expect(screen.getByRole('link', { name: /your security settings/i })).toHaveAttribute('href', '/app/settings/security')
    expect(screen.queryByRole('button', { name: /^link$/i })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^clear 2fa$/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /clear all webauthn credentials/i })).toBeDisabled()
  })

  it('offers the password, identity link and second-factor resets for another user', async () => {
    setupAdminTokenHandlers([])
    renderUserEditPage()

    expect(await screen.findByLabelText('Password')).toBeInTheDocument()
    expect(screen.queryByText(/this is your own account/i)).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^link$/i })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^clear 2fa$/i })).toBeEnabled()
    expect(screen.getByRole('button', { name: /clear all webauthn credentials/i })).toBeEnabled()
  })

  it('renders the Clear 2FA button for an admin viewing another user', async () => {
    setupAdminTokenHandlers([])
    renderUserEditPage()

    expect(await screen.findByText(/two-factor authentication/i)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^clear 2fa$/i })).toBeInTheDocument()
  })

  it('opens the confirmation dialog with the exact spec copy when Clear 2FA is clicked', async () => {
    const user = setupUser()
    setupAdminTokenHandlers([])
    renderUserEditPage()

    await user.click(await screen.findByRole('button', { name: /^clear 2fa$/i }))

    expect(await screen.findByRole('heading', { name: /clear 2fa/i })).toBeInTheDocument()
    expect(
      screen.getByText(
        /this will disable two-factor auth for this user\. they will be able to log in with just their password until they re-enroll\. continue\?/i,
      ),
    ).toBeInTheDocument()
  })

  it('does NOT call the API when Cancel is clicked in the confirmation dialog', async () => {
    const user = setupUser()
    const clearSpy = vi.fn(() => new HttpResponse(null, { status: 204 }))
    server.use(
      http.get(`/api/admin/users/${testIds.alexUser}/tokens`, () => HttpResponse.json([])),
      http.post(`/api/admin/users/${testIds.alexUser}/totp/clear`, clearSpy),
    )
    renderUserEditPage()

    await user.click(await screen.findByRole('button', { name: /^clear 2fa$/i }))
    await screen.findByRole('heading', { name: /clear 2fa/i })

    await user.click(screen.getByRole('button', { name: /cancel/i }))

    await waitFor(() => {
      expect(screen.queryByRole('heading', { name: /clear 2fa/i })).not.toBeInTheDocument()
    })
    expect(clearSpy).not.toHaveBeenCalled()
  })

  it('calls POST /api/admin/users/:id/totp/clear on confirm and shows the success alert', async () => {
    const user = setupUser()
    const clearSpy = vi.fn(() => new HttpResponse(null, { status: 204 }))
    server.use(
      http.get(`/api/admin/users/${testIds.alexUser}/tokens`, () => HttpResponse.json([])),
      http.post(`/api/admin/users/${testIds.alexUser}/totp/clear`, clearSpy),
    )
    renderUserEditPage()

    await user.click(await screen.findByRole('button', { name: /^clear 2fa$/i }))
    await screen.findByRole('heading', { name: /clear 2fa/i })

    const confirmButtons = screen.getAllByRole('button', { name: /^clear 2fa$/i })
    const dialogConfirm = confirmButtons.find((b) => b.closest('[role="dialog"]') !== null)
    expect(dialogConfirm).toBeDefined()
    await user.click(dialogConfirm!)

    await waitFor(() => expect(clearSpy).toHaveBeenCalledOnce())
    expect(
      await screen.findByText(/two-factor authentication has been cleared for this user\./i),
    ).toBeInTheDocument()
  })

  it('shows an error alert if the clear-2FA API call fails', async () => {
    const user = setupUser()
    server.use(
      http.get(`/api/admin/users/${testIds.alexUser}/tokens`, () => HttpResponse.json([])),
      http.post(`/api/admin/users/${testIds.alexUser}/totp/clear`, () =>
        HttpResponse.json({ detail: 'User not found.' }, { status: 404 }),
      ),
    )
    renderUserEditPage()

    await user.click(await screen.findByRole('button', { name: /^clear 2fa$/i }))
    await screen.findByRole('heading', { name: /clear 2fa/i })

    const confirmButtons = screen.getAllByRole('button', { name: /^clear 2fa$/i })
    const dialogConfirm = confirmButtons.find((b) => b.closest('[role="dialog"]') !== null)
    await user.click(dialogConfirm!)

    expect(await screen.findByRole('alert')).toBeInTheDocument()
  })

  it('hides the Clear 2FA panel for a non-admin user', async () => {
    renderUserEditPage(testIds.alexUser, [])

    expect(await screen.findByText(/user management is restricted/i)).toBeInTheDocument()
    expect(screen.queryByText(/two-factor authentication/i)).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^clear 2fa$/i })).not.toBeInTheDocument()
  })
})
