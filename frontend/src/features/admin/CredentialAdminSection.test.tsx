import { screen, render, waitFor } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { ThemeProvider } from '@mui/material/styles'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import { theme } from '../../lib/theme'
import { queryClient } from '../../lib/queryClient'
import { testIds } from '../../test/fixtures'
import { server } from '../../test/server'
import { useAuthStore } from '../auth/authStore'
import { UserEditPage } from './UserEditPage'
import type { PersonalAccessToken } from '../../contracts/generated/identity'

const activeToken: PersonalAccessToken = {
  id: 'ffffffff-ffff-4fff-8fff-ffffffffffff',
  name: 'ci-active-token',
  prefix: 'pat_LIVE',
  createdAtUtc: '2026-01-01T00:00:00Z',
  lastUsedAtUtc: null,
  expiresAtUtc: null,
  revokedAtUtc: null,
  scopes: null,
  ipAllowlist: null,
  notes: null,
}

function renderUserEditPage(userId = testIds.alexUser, userPermissions = ['users.manage']) {
  useAuthStore.setState({
    user: {
      id: testIds.adminUser,
      userName: 'admin',
      displayName: 'Admin',
      email: 'admin@example.com',
      mustChangePassword: false,
      roles: ['Administrator'],
      permissions: userPermissions,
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
    </ThemeProvider>,
  )
}

describe('Credential admin section — section visibility', () => {
  it('renders the Revoke all tokens + Clear 2FA controls for an admin with users.manage', async () => {
    server.use(http.get(`/api/admin/users/${testIds.alexUser}/tokens`, () => HttpResponse.json([activeToken])))
    renderUserEditPage()

    expect(await screen.findByText(/admin oversight/i)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^revoke all$/i })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^clear 2fa$/i })).toBeInTheDocument()
  })

  it('hides the entire credential admin surface for a user without users.manage', async () => {
    renderUserEditPage(testIds.alexUser, [])

    expect(await screen.findByText(/user management is restricted/i)).toBeInTheDocument()
    expect(screen.queryByText(/admin oversight/i)).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^revoke all$/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^clear 2fa$/i })).not.toBeInTheDocument()
  })
})

describe('Credential admin section — Revoke all (endpoint wiring)', () => {
  it('disables the Revoke all button when the target user has no active tokens', async () => {
    server.use(http.get(`/api/admin/users/${testIds.alexUser}/tokens`, () => HttpResponse.json([])))
    renderUserEditPage()

    await screen.findByText(/admin oversight/i)
    expect(screen.getByRole('button', { name: /^revoke all$/i })).toBeDisabled()
  })

  it('enables the Revoke all button when at least one active token exists', async () => {
    server.use(http.get(`/api/admin/users/${testIds.alexUser}/tokens`, () => HttpResponse.json([activeToken])))
    renderUserEditPage()

    await screen.findByText(/admin oversight/i)
    expect(screen.getByRole('button', { name: /^revoke all$/i })).toBeEnabled()
  })

  it('POSTs to /api/admin/users/:userId/tokens/revoke-all on confirm and accepts the { revokedCount } response', async () => {
    const user = setupUser()
    const revokeAllSpy = vi.fn(() => HttpResponse.json({ revokedCount: 1 }, { status: 200 }))
    server.use(
      http.get(`/api/admin/users/${testIds.alexUser}/tokens`, () => HttpResponse.json([activeToken])),
      http.post(`/api/admin/users/${testIds.alexUser}/tokens/revoke-all`, revokeAllSpy),
    )

    renderUserEditPage()

    await screen.findByText(/admin oversight/i)
    await user.click(screen.getByRole('button', { name: /^revoke all$/i }))

    expect(await screen.findByRole('heading', { name: /revoke all tokens/i })).toBeInTheDocument()

    const dialog = screen.getByRole('dialog')
    const confirmButton = findButtonByText(dialog, /^revoke$/i)
    await user.click(confirmButton)

    await waitFor(() => expect(revokeAllSpy).toHaveBeenCalledOnce())
  })

  it('does NOT call the endpoint when Cancel is clicked', async () => {
    const user = setupUser()
    const revokeAllSpy = vi.fn(() => HttpResponse.json({ revokedCount: 0 }, { status: 200 }))
    server.use(
      http.get(`/api/admin/users/${testIds.alexUser}/tokens`, () => HttpResponse.json([activeToken])),
      http.post(`/api/admin/users/${testIds.alexUser}/tokens/revoke-all`, revokeAllSpy),
    )

    renderUserEditPage()

    await screen.findByText(/admin oversight/i)
    await user.click(screen.getByRole('button', { name: /^revoke all$/i }))
    await screen.findByRole('heading', { name: /revoke all tokens/i })

    await user.click(screen.getByRole('button', { name: /cancel/i }))

    await waitFor(() => {
      expect(screen.queryByRole('heading', { name: /revoke all tokens/i })).not.toBeInTheDocument()
    })
    expect(revokeAllSpy).not.toHaveBeenCalled()
  })
})

describe('Credential admin section — Clear 2FA (endpoint wiring)', () => {
  it('POSTs to /api/admin/users/:userId/totp/clear on confirm and surfaces the success alert', async () => {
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

  it('does NOT call the endpoint when Cancel is clicked', async () => {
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

  it('surfaces an error alert if the totp/clear endpoint fails', async () => {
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
})

function findButtonByText(dialog: HTMLElement, name: RegExp): HTMLElement {
  const buttons = Array.from(dialog.querySelectorAll('button'))
  const match = buttons.find((b) => name.test(b.textContent?.trim() ?? ''))
  if (!match) {
    throw new Error(`No button matching ${name} inside dialog`)
  }
  return match
}
