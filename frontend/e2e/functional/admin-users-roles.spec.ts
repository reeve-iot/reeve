import { expect, test } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { json, newApiContext } from '../support/api'
import { loginThroughUi } from '../support/ui'
import { resetDatabase } from '../support/seed'
import { skipWithoutAdminPassword } from '../support/prerequisites'

interface UserSummary {
  id: string
  userName: string
  displayName: string
  email: string | null
  status: string
  roleNames: string[]
}

interface RoleSummary {
  id: string
  name: string
  description: string
  permissionCodes: string[]
  isSystem: boolean
}

test.describe('Admin · Users & Roles', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run admin users & roles e2e tests.')

  test.beforeEach(async ({ request }) => {
    const api = await newApiContext(request)
    try {
      await resetDatabase(api)
    } finally {
      await api.dispose()
    }
  })

  test('admin creates a new role through the UI (preset + custom name) and it persists with the expected permissions', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-role-create`
    const roleName = `E2E Family Role ${suffix}`
    const description = `Family-tier permissions for the ${suffix} demo`

    try {
      await loginThroughUi(page)
      await page.goto('/app/admin/roles')

      await expect(page.getByTestId('roles-table')).toBeVisible({ timeout: 10_000 })
      await expect(page.getByTestId('role-row').first()).toBeVisible({ timeout: 10_000 })
      const initialRowCount = await page.getByTestId('role-row').count()

      await page.getByTestId('create-role-button').click()
      const dialog = page.getByRole('dialog')
      await expect(dialog).toBeVisible()
      await expect(dialog.getByRole('heading', { name: 'Create new role' })).toBeVisible()

      await dialog.getByRole('textbox', { name: 'Name', exact: true }).fill(roleName)
      await dialog.getByRole('textbox', { name: 'Description', exact: true }).fill(description)

      await dialog
        .locator('.MuiCard-root')
        .filter({ hasText: 'run scenes' })
        .getByRole('button', { name: /Use this preset/i })
        .click()

      await dialog.getByRole('button', { name: 'Create Role' }).click()
      await expect(dialog).not.toBeVisible({ timeout: 10_000 })

      await expect(page.getByTestId('role-row')).toHaveCount(initialRowCount + 1, { timeout: 10_000 })

      const roles = await json<RoleSummary[]>(await api.get('/api/admin/roles'), 'list roles')
      const created = roles.find((role) => role.name === roleName)
      expect(created, `role "${roleName}" should be persisted`).toBeDefined()
      expect(created!.description).toBe(description)
      expect(new Set(created!.permissionCodes)).toEqual(new Set([
        'rooms.view',
        'devices.view',
        'devices.control',
        'scenes.control',
        'dashboards.view',
        'dashboards.edit',
        'geofences.view',
        'locations.view',
      ]))
    } finally {
      await api.dispose()
    }
  })

  test('system roles render with a System chip and the edit/delete buttons are disabled', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-role-system`

    try {
      await loginThroughUi(page)
      await page.goto('/app/admin/roles')

      const adminRow = page.getByTestId('role-row').filter({ hasText: 'Administrator' })
      await expect(adminRow).toBeVisible({ timeout: 10_000 })

      await expect(adminRow.locator('.MuiChip-root').filter({ hasText: 'System' })).toBeVisible()

      await expect(adminRow.getByTestId('role-edit-button')).toBeDisabled()
      await expect(adminRow.getByTestId('role-delete-button')).toBeDisabled()

      void suffix
    } finally {
      await api.dispose()
    }
  })

  test('admin creates a new user through the Add User dialog and the user appears in the table with the assigned role', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-user-create`
    const userName = `alice-${suffix}`
    const displayName = `Alice ${suffix}`
    const email = `alice-${suffix}@e2e.local`
    const password = `P@ssword-${suffix}`

    try {
      const role = await json<RoleSummary>(
        await api.post('/api/admin/roles', {
          data: {
            name: `Viewer ${suffix}`,
            description: 'Viewer role for e2e user-create test',
            permissionCodes: ['rooms.view', 'devices.view'],
          },
        }),
        'seed viewer role',
      )

      await loginThroughUi(page)
      await page.goto('/app/admin/users')

      await expect(page.getByTestId('users-table')).toBeVisible({ timeout: 10_000 })
      await expect(page.getByTestId('user-row').first()).toBeVisible({ timeout: 10_000 })
      const initialUserCount = await page.getByTestId('user-row').count()

      await page.getByTestId('add-user-button').click()
      const dialog = page.getByRole('dialog')
      await expect(dialog).toBeVisible()
      await expect(dialog.getByRole('heading', { name: 'Add new user' })).toBeVisible()

      await dialog.getByLabel('Username').fill(userName)
      await dialog.getByLabel('Display name').fill(displayName)
      await dialog.getByLabel('Email').fill(email)
      await dialog.getByLabel('Password').fill(password)
      await dialog.getByRole('checkbox', { name: `Viewer ${suffix}` }).check()

      await dialog.getByRole('button', { name: 'Create user' }).click()
      await expect(dialog).not.toBeVisible({ timeout: 10_000 })

      await expect(page.getByTestId('user-row')).toHaveCount(initialUserCount + 1, { timeout: 10_000 })
      const newRow = page.getByTestId('user-row').filter({ hasText: displayName })
      await expect(newRow).toBeVisible()
      await expect(newRow).toContainText(`Viewer ${suffix}`)

      const users = await json<UserSummary[]>(await api.get('/api/admin/users'), 'list users')
      const created = users.find((u) => u.userName === userName)
      expect(created, `user "${userName}" should be persisted`).toBeDefined()
      expect(created!.displayName).toBe(displayName)
      expect(created!.email).toBe(email)
      expect(created!.status).toBe('Active')
      expect(created!.roleNames).toContain(`Viewer ${suffix}`)
      void role
    } finally {
      await api.dispose()
    }
  })

  test('Delete User confirmation dialog requires explicit confirm and only then removes the row', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-user-delete`
    const userName = `delete-me-${suffix}`
    const displayName = `Delete Me ${suffix}`

    try {
      const role = await json<RoleSummary>(
        await api.post('/api/admin/roles', {
          data: {
            name: `Viewer ${suffix}`,
            description: 'Viewer role for delete test',
            permissionCodes: ['devices.view'],
          },
        }),
        'seed role',
      )
      await json<UserSummary>(
        await api.post('/api/admin/users', {
          data: {
            userName,
            displayName,
            email: `${userName}@e2e.local`,
            status: 'Active',
            password: 'DeleteMe-Now!',
            roleIds: [role.id],
          },
        }),
        'seed user',
      )

      await loginThroughUi(page)
      await page.goto('/app/admin/users')

      const row = page.getByTestId('user-row').filter({ hasText: displayName })
      await expect(row).toBeVisible({ timeout: 10_000 })

      await row.getByTestId('user-delete-button').click()

      const confirmDialog = page.getByRole('dialog', { name: 'Delete user' })
      await expect(confirmDialog).toBeVisible()
      await confirmDialog.getByRole('button', { name: 'Cancel' }).click()
      await expect(confirmDialog).not.toBeVisible()
      await expect(row).toBeVisible()

      await row.getByTestId('user-delete-button').click()
      await expect(confirmDialog).toBeVisible()
      await confirmDialog.getByRole('button', { name: 'Delete', exact: true }).click()
      await expect(confirmDialog).not.toBeVisible({ timeout: 10_000 })
      await expect(row).toHaveCount(0, { timeout: 10_000 })

      const users = await json<UserSummary[]>(await api.get('/api/admin/users'), 'list users post-delete')
      expect(users.some((u) => u.userName === userName)).toBe(false)
    } finally {
      await api.dispose()
    }
  })

  test('The lone administrator cannot be deleted from the UI (delete button disabled, no destructive surface)', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-user-last-admin`

    try {
      await loginThroughUi(page)
      await page.goto('/app/admin/users')

      const adminRow = page.getByTestId('user-row').filter({ hasText: 'Administrator' })
      await expect(adminRow).toBeVisible({ timeout: 10_000 })

      await expect(adminRow.getByTestId('user-delete-button')).toBeDisabled()
      await expect(
        adminRow.getByRole('button', { name: 'Cannot delete the last administrator' }),
      ).toBeVisible()

      void suffix
    } finally {
      await api.dispose()
    }
  })
})
