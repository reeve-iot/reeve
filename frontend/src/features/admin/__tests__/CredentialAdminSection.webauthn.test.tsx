import { screen, render, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { describe, expect, it, vi } from 'vitest'
import { http, HttpResponse } from 'msw'
import { ThemeProvider } from '@mui/material/styles'
import { QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import { theme } from '../../../lib/theme'
import { queryClient } from '../../../lib/queryClient'
import { testIds } from '../../../test/fixtures'
import { server } from '../../../test/server'
import { useAuthStore } from '../../auth/authStore'
import { UserEditPage } from '../UserEditPage'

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

describe('CredentialAdminSection — WebAuthn clear', () => {
  it('renders "Clear all WebAuthn credentials" button for admin with users.manage', async () => {
    server.use(
      http.get(`/api/admin/users/${testIds.alexUser}/tokens`, () => HttpResponse.json([])),
    )

    renderUserEditPage()

    expect(await screen.findByRole('button', { name: /clear all webauthn/i })).toBeInTheDocument()
  })

  it('hides "Clear all WebAuthn credentials" button when user lacks users.manage', async () => {
    renderUserEditPage(testIds.alexUser, [])

    expect(await screen.findByText(/user management is restricted/i)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /clear all webauthn/i })).not.toBeInTheDocument()
  })

  it('shows "Security keys (WebAuthn)" label in the admin section', async () => {
    server.use(
      http.get(`/api/admin/users/${testIds.alexUser}/tokens`, () => HttpResponse.json([])),
    )

    renderUserEditPage()

    expect(await screen.findByText(/security keys \(webauthn\)/i)).toBeInTheDocument()
  })

  it('opens confirmation dialog when "Clear all WebAuthn" button is clicked', async () => {
    const user = setupUser()
    server.use(
      http.get(`/api/admin/users/${testIds.alexUser}/tokens`, () => HttpResponse.json([])),
    )

    renderUserEditPage()

    await user.click(await screen.findByRole('button', { name: /clear all webauthn/i }))

    expect(await screen.findByRole('dialog')).toBeInTheDocument()
    expect(screen.getByRole('heading', { name: /clear all webauthn credentials/i })).toBeInTheDocument()
  })

  it('Cancel closes the dialog without calling the endpoint', async () => {
    const user = setupUser()
    const clearSpy = vi.fn(() => HttpResponse.json({ revokedCount: 0 }))
    server.use(
      http.get(`/api/admin/users/${testIds.alexUser}/tokens`, () => HttpResponse.json([])),
      http.post(`/api/admin/users/${testIds.alexUser}/webauthn/clear`, clearSpy),
    )

    renderUserEditPage()

    await user.click(await screen.findByRole('button', { name: /clear all webauthn/i }))
    await screen.findByRole('dialog')

    await user.click(screen.getByRole('button', { name: /cancel/i }))

    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })
    expect(clearSpy).not.toHaveBeenCalled()
  })

  it('POSTs to /api/admin/users/:userId/webauthn/clear on confirm', async () => {
    const user = setupUser()
    const clearSpy = vi.fn(() => HttpResponse.json({ revokedCount: 2 }))
    server.use(
      http.get(`/api/admin/users/${testIds.alexUser}/tokens`, () => HttpResponse.json([])),
      http.post(`/api/admin/users/${testIds.alexUser}/webauthn/clear`, clearSpy),
    )

    renderUserEditPage()

    await user.click(await screen.findByRole('button', { name: /clear all webauthn/i }))
    const dialog = await screen.findByRole('dialog')

    const dialogButton = findButtonByText(dialog as HTMLElement, /clear all webauthn/i)
    await user.click(dialogButton)

    await waitFor(() => expect(clearSpy).toHaveBeenCalledOnce())
  })

  it('shows revoked count in success alert after clearing WebAuthn credentials', async () => {
    const user = setupUser()
    server.use(
      http.get(`/api/admin/users/${testIds.alexUser}/tokens`, () => HttpResponse.json([])),
      http.post(`/api/admin/users/${testIds.alexUser}/webauthn/clear`, () =>
        HttpResponse.json({ revokedCount: 3 }),
      ),
    )

    renderUserEditPage()

    await user.click(await screen.findByRole('button', { name: /clear all webauthn/i }))
    const dialog1 = await screen.findByRole('dialog')
    await user.click(findButtonByText(dialog1 as HTMLElement, /clear all webauthn/i))

    expect(await screen.findByText(/revoked 3 security/i)).toBeInTheDocument()
  })

  it('shows success with singular "key" when revokedCount is 1', async () => {
    const user = setupUser()
    server.use(
      http.get(`/api/admin/users/${testIds.alexUser}/tokens`, () => HttpResponse.json([])),
      http.post(`/api/admin/users/${testIds.alexUser}/webauthn/clear`, () =>
        HttpResponse.json({ revokedCount: 1 }),
      ),
    )

    renderUserEditPage()

    await user.click(await screen.findByRole('button', { name: /clear all webauthn/i }))
    const dialog2 = await screen.findByRole('dialog')
    await user.click(findButtonByText(dialog2 as HTMLElement, /clear all webauthn/i))

    expect(await screen.findByText(/revoked 1 security key for this user/i)).toBeInTheDocument()
  })

  it('surfaces error alert when webauthn/clear endpoint fails', async () => {
    const user = setupUser()
    server.use(
      http.get(`/api/admin/users/${testIds.alexUser}/tokens`, () => HttpResponse.json([])),
      http.post(`/api/admin/users/${testIds.alexUser}/webauthn/clear`, () =>
        HttpResponse.json({ title: 'Not Found', detail: 'User not found.', status: 404 }, { status: 404 }),
      ),
    )

    renderUserEditPage()

    await user.click(await screen.findByRole('button', { name: /clear all webauthn/i }))
    const dialog3 = await screen.findByRole('dialog')
    await user.click(findButtonByText(dialog3 as HTMLElement, /clear all webauthn/i))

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
