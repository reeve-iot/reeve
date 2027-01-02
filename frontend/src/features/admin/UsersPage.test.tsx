import { screen, render, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { describe, expect, it } from 'vitest'
import { http, HttpResponse } from 'msw'
import { testIds } from '../../test/fixtures'
import { server } from '../../test/server'

import { UsersPage } from './UsersPage'
import { ThemeProvider } from '@mui/material/styles'
import { QueryClientProvider } from '@tanstack/react-query'
import { theme } from '../../lib/theme'
import { queryClient } from '../../lib/queryClient'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import { useAuthStore } from '../auth/authStore'
import type { CurrentUser } from '../../contracts/generated/identity'
import { changesFrom } from '../../test/changes'

function renderUsersPage(userPermissions = ['users.manage'], features?: CurrentUser['features']) {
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
        <MemoryRouter initialEntries={['/app/admin/users']}>
          <Routes>
            <Route path="/app/admin/users" element={<UsersPage />} />
            <Route path="/app/admin/users/:userId" element={<div>User Edit Page</div>} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </ThemeProvider>
  )
}

describe('UsersPage', () => {
  it('renders the user table with all users', async () => {
    renderUsersPage()

    expect(await screen.findByText(/bootstrap admin/i)).toBeInTheDocument()
    expect(screen.getByText(/alex member/i)).toBeInTheDocument()
    expect(screen.getByText(/sam observer/i)).toBeInTheDocument()

    expect(screen.getByRole('columnheader', { name: /display name/i })).toBeInTheDocument()
    expect(screen.getByRole('columnheader', { name: /username/i })).toBeInTheDocument()
    expect(screen.getByRole('columnheader', { name: /email/i })).toBeInTheDocument()
    expect(screen.getByRole('columnheader', { name: /status/i })).toBeInTheDocument()
    expect(screen.getByRole('columnheader', { name: /roles/i })).toBeInTheDocument()
  })

  it('keeps the users visible and disables the write controls with the notice while user management is switched off', async () => {
    renderUsersPage(['users.manage'], { matterBridge: true, managedFeatures: [], userManagement: false })

    expect(await screen.findByText(/alex member/i)).toBeInTheDocument()
    expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
    expect(screen.getByTestId('add-user-button')).toBeDisabled()
    screen.getAllByTestId('user-delete-button').forEach((button) => expect(button).toBeDisabled())
    screen.getAllByTestId('user-edit-button').forEach((button) => expect(button).toBeEnabled())
  })

  it('shows restriction message when permissions are missing', async () => {
    renderUsersPage([])

    expect(await screen.findByText(/user management is restricted/i)).toBeInTheDocument()
  })

  it('opens "Add User" dialog and creates a user', async () => {
    const user = setupUser()
    renderUsersPage()

    await user.click(await screen.findByRole('button', { name: /add user/i }))

    expect(screen.getByText(/add new user/i)).toBeInTheDocument()

    await user.type(screen.getByLabelText(/username/i), 'newuser')
    await user.type(screen.getByLabelText(/display name/i), 'New User')
    await user.type(screen.getByLabelText(/email/i), 'new@example.com')
    await user.type(screen.getByLabelText(/password/i), 'password123')

    await user.click(screen.getByRole('button', { name: /create user/i }))

    await changesFrom()('User')
    await waitFor(() => {
      expect(screen.queryByText(/add new user/i)).not.toBeInTheDocument()
    })

    expect(await screen.findByText('New User')).toBeInTheDocument()
  })

  it('navigates to edit page when edit button is clicked', async () => {
    const user = setupUser()
    renderUsersPage()

    const alexRow = (await screen.findByText(/alex member/i)).closest('tr')!
    const editButton = within(alexRow).getByRole('button', { name: /edit user/i })

    await user.click(editButton)

    expect(await screen.findByText(/user edit page/i)).toBeInTheDocument()
  })

  it('disables delete button for the last administrator', async () => {
    renderUsersPage()

    const adminRow = (await screen.findByText(/bootstrap admin/i)).closest('tr')!
    const deleteButton = within(adminRow).getByRole('button', { name: /cannot delete the last administrator/i })

    expect(deleteButton).toBeDisabled()
  })

  it('deletes a non-admin user after confirmation', async () => {
    const user = setupUser()
    renderUsersPage()

    const samRow = (await screen.findByText(/sam observer/i)).closest('tr')!
    const deleteButton = within(samRow).getByRole('button', { name: /delete user/i })

    await user.click(deleteButton)

    expect(await screen.findByText(/are you sure you want to delete user/i)).toBeInTheDocument()
    const dialog = screen.getByRole('dialog')
    expect(within(dialog).getByText(/sam observer/i)).toBeInTheDocument()

    const confirmButton = within(dialog).getByRole('button', { name: /^delete$/i })
    await user.click(confirmButton)

    await changesFrom()('User')
    await waitFor(() => {
      expect(screen.queryAllByText(/sam observer/i)).toHaveLength(0)
    })
  })

  it('keeps the user and says why when the Matter bridge acts for them', async () => {
    server.use(
      http.delete('/api/admin/users/:id', () =>
        HttpResponse.json(
          {
            title: 'Conflict',
            detail: 'The Matter bridge acts for Sam Observer. Choose another user on the Matter bridge page first.',
            status: 409,
            code: 'matter_bridge_identity',
          },
          { status: 409 },
        ),
      ),
    )
    const user = setupUser()
    renderUsersPage()

    const samRow = (await screen.findByText(/sam observer/i)).closest('tr')!
    await user.click(within(samRow).getByRole('button', { name: /delete user/i }))
    const dialog = screen.getByRole('dialog')
    await user.click(within(dialog).getByRole('button', { name: /^delete$/i }))

    expect(await within(dialog).findByRole('alert')).toHaveTextContent(
      'The Matter bridge acts for Sam Observer. Choose another user on the Matter bridge page first.',
    )
  })

  it('shows loading state while users are being fetched', () => {
    server.use(
      http.get('/api/admin/users', async () => {
        await new Promise(() => {})
      }),
    )

    renderUsersPage()

    expect(screen.getByText(/loading users/i)).toBeInTheDocument()
  })

  it('shows empty state when no users exist', async () => {
    server.use(
      http.get('/api/admin/users', () => HttpResponse.json([])),
    )

    renderUsersPage()

    expect(await screen.findByText(/no users found/i)).toBeInTheDocument()
  })

  it('shows "No roles" for users without any role', async () => {
    server.use(
      http.get('/api/admin/users', () =>
        HttpResponse.json([
          {
            id: testIds.alexUser,
            userName: 'noroles',
            displayName: 'No Roles User',
            email: 'noroles@example.com',
            status: 'Active',
            isBuiltInAdministrator: false,
            hasLocalCredential: true,
            roleIds: [],
            roleNames: [],
            externalIdentityLinks: [],
          },
        ]),
      ),
    )

    renderUsersPage()

    const row = (await screen.findByText(/no roles user/i)).closest('tr')!
    expect(within(row).getByText('No roles')).toBeInTheDocument()
  })

  it('shows external identity chips for linked identities', async () => {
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
                subject: 'sub-123',
                linkedAtUtc: '2026-03-31T18:00:00Z',
              },
            ],
          },
        ]),
      ),
    )

    renderUsersPage()

    expect(await screen.findByText('Authentik')).toBeInTheDocument()
  })

  it('cancels delete dialog without deleting', async () => {
    const user = setupUser()
    renderUsersPage()

    const samRow = (await screen.findByText(/sam observer/i)).closest('tr')!
    const deleteButton = within(samRow).getByRole('button', { name: /delete user/i })

    await user.click(deleteButton)

    expect(await screen.findByRole('dialog')).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: /^cancel$/i }))

    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })
    expect(screen.getByText(/sam observer/i)).toBeInTheDocument()
  })

  it('cancels add user dialog', async () => {
    const user = setupUser()
    renderUsersPage()

    await user.click(await screen.findByRole('button', { name: /add user/i }))
    expect(screen.getByText(/add new user/i)).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: /^cancel$/i }))

    await waitFor(() => {
      expect(screen.queryByText(/add new user/i)).not.toBeInTheDocument()
    })
  })
})
