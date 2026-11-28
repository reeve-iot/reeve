import { render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { describe, expect, it } from 'vitest'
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

const liveLinkId = 'aaaabbbb-cccc-4ddd-8eee-ffffaaaabbbb'
const secondLiveLinkId = 'bbbbcccc-dddd-4eee-8fff-aaaabbbbcccc'

const deadLinkId = 'ccccdddd-eeee-4fff-8aaa-bbbbccccdddd'

interface LinkRow {
  id: string
  providerName: string
  issuer: string
  subject: string
}

const authentikLink: LinkRow = {
  id: liveLinkId,
  providerName: 'Authentik',
  issuer: 'https://auth.example.com',
  subject: 'sub-user-123',
}

const keycloakLink: LinkRow = {
  id: secondLiveLinkId,
  providerName: 'Keycloak',
  issuer: 'https://second.example.com',
  subject: 'sub-user-456',
}

const retiredLink: LinkRow = {
  id: deadLinkId,
  providerName: 'Retired',
  issuer: 'https://retired.example.com',
  subject: 'sub-user-789',
}

function account(links: LinkRow[], hasLocalCredential: boolean) {
  return {
    id: testIds.alexUser,
    userName: 'alex',
    displayName: 'Alex Member',
    email: 'alex@example.com',
    status: 'Active',
    isBuiltInAdministrator: false,
    hasLocalCredential,
    roleIds: [],
    roleNames: ['Household Member'],
    externalIdentityLinks: links.map((link) => ({
      id: link.id,
      providerName: link.providerName,
      issuer: link.issuer,
      subject: link.subject,
      linkedAtUtc: '2026-01-15T10:00:00Z',
    })),
  }
}

function arrange(options: {
  rows: LinkRow[]
  hasPassword: boolean
  usable: LinkRow[]
}) {
  server.use(
    http.get('/api/admin/users', () => HttpResponse.json([account(options.rows, options.hasPassword)])),
    http.get(`/api/admin/users/${testIds.alexUser}/sign-in-methods`, () =>
      HttpResponse.json({
        hasPassword: options.hasPassword,
        usableLinks: options.usable.map((link) => ({ linkId: link.id, providerName: link.providerName })),
      }),
    ),
  )
}

function renderUserEditPage(userId = testIds.alexUser) {
  useAuthStore.setState({
    user: {
      id: testIds.adminUser,
      userName: 'admin',
      displayName: 'Admin',
      email: 'admin@example.com',
      mustChangePassword: false,
      roles: ['Administrator'],
      permissions: ['users.manage'],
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

describe('UserEditPage — the unlink control agrees with the invariant', () => {
  it('disables the unlink control when removing that link would leave no way in', async () => {
    arrange({ rows: [authentikLink], hasPassword: false, usable: [authentikLink] })

    renderUserEditPage()

    const unlink = await screen.findByRole('button', { name: /unlink authentik identity/i })
    await waitFor(() => expect(unlink).toBeDisabled())
  })

  it('names the order to do things in, rather than only refusing', async () => {
    arrange({ rows: [authentikLink], hasPassword: false, usable: [authentikLink] })

    renderUserEditPage()

    expect(await screen.findByText(/Set a password on this account first, then unlink\./i)).toBeInTheDocument()
  })

  it('leaves the control enabled when the account has a password', async () => {
    arrange({ rows: [authentikLink], hasPassword: true, usable: [authentikLink] })

    renderUserEditPage()

    const unlink = await screen.findByRole('button', { name: /unlink authentik identity/i })
    await waitFor(() => expect(unlink).toBeEnabled())
    expect(screen.queryByText(/Set a password on this account first/i)).not.toBeInTheDocument()
  })

  it('leaves the control enabled when a second live link would remain', async () => {
    arrange({
      rows: [authentikLink, keycloakLink],
      hasPassword: false,
      usable: [authentikLink, keycloakLink],
    })

    renderUserEditPage()

    const unlink = await screen.findByRole('button', { name: /unlink authentik identity/i })
    await waitFor(() => expect(unlink).toBeEnabled())
    expect(await screen.findByRole('button', { name: /unlink keycloak identity/i })).toBeEnabled()
  })

  it('leaves the control enabled for a DEAD link, the case the row count gets backwards', async () => {
    arrange({ rows: [retiredLink], hasPassword: false, usable: [] })

    renderUserEditPage()

    const unlink = await screen.findByRole('button', { name: /unlink retired identity/i })
    await waitFor(() => expect(unlink).toBeEnabled())
    expect(screen.queryByText(/Set a password on this account first/i)).not.toBeInTheDocument()
  })

  it("renders the server's 409 refusal rather than a generic failure", async () => {
    const user = setupUser()
    arrange({ rows: [authentikLink], hasPassword: true, usable: [authentikLink] })
    server.use(
      http.delete(`/api/admin/users/${testIds.alexUser}/external-identities/:linkId`, () =>
        HttpResponse.json(
          {
            title: 'Conflict',
            status: 409,
            detail: 'Set a password on this account first, then unlink.',
            errorCode: 'would_leave_no_sign_in_method',
          },
          { status: 409 },
        ),
      ),
    )

    renderUserEditPage()

    await user.click(await screen.findByRole('button', { name: /unlink authentik identity/i }))
    await user.click(await screen.findByRole('button', { name: /^unlink$/i }))

    expect(await screen.findByText('Set a password on this account first, then unlink.')).toBeInTheDocument()
  })

  it('leaves the control enabled when the sign-in-methods view cannot be read at all', async () => {
    server.use(
      http.get('/api/admin/users', () => HttpResponse.json([account([authentikLink], false)])),
      http.get(`/api/admin/users/${testIds.alexUser}/sign-in-methods`, () =>
        HttpResponse.json({ title: 'Forbidden', status: 403, detail: 'Forbidden' }, { status: 403 }),
      ),
    )

    renderUserEditPage()

    expect(await screen.findByRole('button', { name: /unlink authentik identity/i })).toBeEnabled()
  })
})
