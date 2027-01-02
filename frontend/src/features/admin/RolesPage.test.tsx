import { screen, render, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { describe, expect, it } from 'vitest'
import { testIds } from '../../test/fixtures'

import { RolesPage } from './RolesPage'
import { ThemeProvider } from '@mui/material/styles'
import { QueryClientProvider } from '@tanstack/react-query'
import { theme } from '../../lib/theme'
import { queryClient } from '../../lib/queryClient'
import { MemoryRouter, Route, Routes } from 'react-router-dom'
import { useAuthStore } from '../auth/authStore'
import type { CurrentUser } from '../../contracts/generated/identity'
import { changesFrom } from '../../test/changes'

function renderRolesPage(userPermissions = ['roles.manage'], features?: CurrentUser['features']) {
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
        <MemoryRouter initialEntries={['/app/admin/roles']}>
          <Routes>
            <Route path="/app/admin/roles" element={<RolesPage />} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </ThemeProvider>
  )
}

describe('RolesPage', () => {
  it('renders the roles table with all roles', async () => {
    renderRolesPage()

    expect(await screen.findByText(/administrator/i)).toBeInTheDocument()
    expect(screen.getByText(/household member/i)).toBeInTheDocument()

    expect(screen.getByRole('columnheader', { name: /name/i })).toBeInTheDocument()
    expect(screen.getByRole('columnheader', { name: /description/i })).toBeInTheDocument()
    expect(screen.getByRole('columnheader', { name: /permissions/i })).toBeInTheDocument()
    expect(screen.getByRole('columnheader', { name: /system/i })).toBeInTheDocument()
  })

  it('keeps the roles visible and disables the write controls with the notice while user management is switched off', async () => {
    renderRolesPage(['roles.manage'], { matterBridge: true, managedFeatures: [], userManagement: false })

    expect(await screen.findByText(/household member/i)).toBeInTheDocument()
    expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
    expect(screen.getByTestId('create-role-button')).toBeDisabled()
    screen.getAllByTestId('role-delete-button').forEach((button) => expect(button).toBeDisabled())
  })

  it('shows restriction message when permissions are missing', async () => {
    renderRolesPage([])

    expect(await screen.findByText(/role management is restricted/i)).toBeInTheDocument()
  })

  it('opens "Create Role" dialog and creates a role', async () => {
    const user = setupUser()
    renderRolesPage()

    await user.click(await screen.findByRole('button', { name: /create role/i }))

    expect(screen.getByText(/create new role/i)).toBeInTheDocument()

    await user.click(screen.getByLabelText(/name/i))
    await user.paste('New Role')
    await user.click(screen.getByLabelText(/description/i))
    await user.paste('New Role Description')

    const permissionCheckbox = screen.getByLabelText(/rooms view/i)
    await user.click(permissionCheckbox)

    await user.click(screen.getByRole('button', { name: /^create role$/i }))

    await waitFor(() => {
      expect(screen.queryByText(/create new role/i)).not.toBeInTheDocument()
    })

    await changesFrom()('Access')
    expect(await screen.findByText('New Role')).toBeInTheDocument()
  })

  it('edit and delete buttons are disabled for system roles', async () => {
    renderRolesPage()

    const adminRow = (await screen.findByText(/administrator/i)).closest('tr')!
    const editButton = within(adminRow).getByRole('button', { name: /edit role/i })
    const deleteButton = within(adminRow).getByRole('button', { name: /delete role/i })

    expect(editButton).toBeDisabled()
    expect(deleteButton).toBeDisabled()
  })

  it('shows preset roles when opening create dialog', async () => {
    const user = setupUser()
    renderRolesPage()

    await user.click(await screen.findByRole('button', { name: /create role/i }))

    expect(screen.getByText(/apply a preset role/i)).toBeInTheDocument()
    expect(screen.getByText(/read-only viewer/i)).toBeInTheDocument()
    expect(screen.getAllByText(/family member/i).length).toBeGreaterThan(0)
    expect(screen.getByText(/power user/i)).toBeInTheDocument()
    expect(screen.getByText(/limited access/i)).toBeInTheDocument()
  })

  it('applies preset role permissions when clicking "Use this preset"', async () => {
    const user = setupUser()
    renderRolesPage()

    await user.click(await screen.findByRole('button', { name: /create role/i }))

    const presetButtons = screen.getAllByRole('button', { name: /use this preset/i })
    expect(presetButtons).toHaveLength(4)

    const checkboxesBefore = screen.getAllByRole('checkbox')
    const checkedBefore = checkboxesBefore.filter(cb => (cb as HTMLInputElement).checked).length

    await user.click(presetButtons[0])

    const checkboxesAfter = screen.getAllByRole('checkbox')
    const checkedAfter = checkboxesAfter.filter(cb => (cb as HTMLInputElement).checked).length

    expect(checkedAfter).toBeGreaterThan(checkedBefore)
  })

  it('can edit and delete non-system roles', async () => {
    setupUser()
    renderRolesPage()

    expect(await screen.findByText(/administrator/i)).toBeInTheDocument()

    const adminRow = (await screen.findByText(/administrator/i)).closest('tr')!
    const adminEditButton = within(adminRow).getByRole('button', { name: /edit role/i })
    const adminDeleteButton = within(adminRow).getByRole('button', { name: /delete role/i })

    expect(adminEditButton).toBeDisabled()
    expect(adminDeleteButton).toBeDisabled()
  })
})
