import { randomUUID } from 'node:crypto'
import { expect, request, test } from '@playwright/test'
import { API_BASE_URL, RUN_ID } from './support/env'
import { expectStatus, json, newApiContext, newVirtualDevicesContext, waitFor } from './support/api'
import { createVirtualLight, ensureVirtualDevicesPlugin, resetVirtualDevices, resyncVirtualDevices, waitForDeviceBySourceId } from './support/virtual-devices'
import { chooseNativeOption, loginThroughUi, signOut } from './support/ui'
import { skipWithoutAdminPassword } from './support/prerequisites'

test.describe.serial('UI auth, users and permissions', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run UI E2E tests.')

  test.setTimeout(300_000)

  test('requires authentication, creates a role and user in the UI, then upgrades permissions in the UI', async ({ page }, testInfo) => {
    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}`
    const roleName = `E2E UI Limited ${suffix}`
    const userName = `e2e-ui-user-${suffix}`
    const displayName = `E2E UI User ${suffix}`
    const password = `E2E-ui-${suffix}!`

    await page.goto('/app/dashboard')
    await expect(page).toHaveURL(/\/login/)
    await expect(page.getByRole('heading', { name: /sign in to reeve/i })).toBeVisible()

    await loginThroughUi(page)

    await page.goto('/app/admin/users')
    await page.getByRole('tab', { name: 'Roles' }).click()
    await page.getByRole('button', { name: 'Create Role' }).click()
    const roleDialog = page.getByRole('dialog', { name: 'Create new role' })
    await roleDialog.getByRole('textbox', { name: 'Name', exact: true }).fill(roleName)
    await roleDialog.getByRole('textbox', { name: 'Description', exact: true }).fill('Limited E2E role created through UI')
    await roleDialog.getByLabel(/View devices/i).check()
    await roleDialog.getByRole('button', { name: 'Create Role' }).click()
    await expect(page.getByRole('cell', { name: roleName })).toBeVisible()

    await page.getByRole('tab', { name: 'Users' }).click()
    await page.getByRole('button', { name: 'Add User' }).click()
    const userDialog = page.getByRole('dialog', { name: 'Add new user' })
    await userDialog.getByLabel('Username').fill(userName)
    await userDialog.getByLabel('Display name').fill(displayName)
    await userDialog.getByLabel('Email').fill(`${userName}@e2e.local`)
    await userDialog.getByLabel('Password').fill(password)
    await userDialog.getByLabel(roleName).check()
    await userDialog.getByRole('button', { name: 'Create user' }).click()
    await expect(page.getByRole('cell', { name: displayName })).toBeVisible()

    await signOut(page)
    await loginThroughUi(page, userName, password)
    const limited = await json<{ permissions: string[] }>(
      await page.request.get('/api/auth/me'),
      'read the session of the user just created through the UI',
    )
    expect(limited.permissions, 'the role created through the UI did not carry View devices').toContain(
      'devices.view',
    )
    expect(limited.permissions, 'this role was created WITHOUT Manage users').not.toContain('users.manage')
    await expect(page.getByRole('link', { name: 'Users & roles' })).toHaveCount(0)
    await page.goto('/app/admin/users')
    await expect(page.getByText('User management is restricted')).toBeVisible()

    await signOut(page)
    await loginThroughUi(page)
    await page.goto('/app/admin/users')
    await page.getByRole('tab', { name: 'Roles' }).click()
    const roleRow = page.getByRole('row').filter({ hasText: roleName })
    await roleRow.getByRole('button', { name: 'Edit role' }).click()
    const editDialog = page.getByRole('dialog', { name: 'Edit role' })
    await editDialog.getByLabel(/Manage users/i).check()
    await editDialog.getByRole('button', { name: 'Update role' }).click()
    await expect(editDialog).toBeHidden()

    await signOut(page)
    await loginThroughUi(page, userName, password)
    await page.goto('/app/admin/users')
    await expect(page).toHaveURL(/\/app\/admin\/users/)
    await expect(page.getByRole('heading', { name: 'Users' })).toBeVisible()
  })

  test('changes per-user device access in the UI and verifies hidden/view-only behavior', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}`
    const sourceId = `e2e-ui-permission-light-${suffix}`
    const deviceName = `E2E UI Permission Light ${suffix}`
    const role = await json<{ id: string }>(
      await api.post('/api/admin/roles', {
        data: { name: `E2E UI Viewer ${suffix}`, description: 'UI device access role', permissionCodes: ['devices.view'] },
      }),
      'create viewer role',
    )
    const userName = `e2e-ui-viewer-${suffix}`
    const displayName = `E2E UI Viewer ${suffix}`
    const password = `E2E-view-${suffix}!`
    const user = await json<{ id: string }>(
      await api.post('/api/admin/users', {
        data: {
          userName,
          displayName,
          email: `${userName}@e2e.local`,
          status: 'Active',
          password,
          roleIds: [role.id],
        },
      }),
      'create viewer user',
    )

    await resetVirtualDevices(virtual)
    await createVirtualLight(virtual, sourceId, deviceName)
    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    await waitForDeviceBySourceId(api, sourceId)

    await loginThroughUi(page)
    await page.goto(`/app/admin/users/${user.id}`)
    await expect(page.getByText(`Edit user: ${displayName}`)).toBeVisible()

    const accessSelect = page.getByLabel(`Access override for ${deviceName}`).first()
    await chooseNativeOption(accessSelect, 'Hidden')
    await expect.poll(async () => {
      const rows = await json<Array<{ deviceName: string; overrideMode: string }>>(
        await api.get(`/api/admin/users/${user.id}/device-access`),
        'get hidden access rows',
      )
      return rows.find((row) => row.deviceName === deviceName)?.overrideMode
    }).toBe('Hidden')

    await signOut(page)
    await loginThroughUi(page, userName, password)
    await page.goto('/app/devices')
    await page.getByLabel('Search').fill(sourceId)
    await expect(page.getByText(deviceName)).toHaveCount(0)

    await signOut(page)
    await loginThroughUi(page)
    await page.goto(`/app/admin/users/${user.id}`)
    await chooseNativeOption(page.getByLabel(`Access override for ${deviceName}`).first(), 'View only')
    await expect.poll(async () => {
      const rows = await json<Array<{ deviceName: string; overrideMode: string }>>(
        await api.get(`/api/admin/users/${user.id}/device-access`),
        'get view-only access rows',
      )
      return rows.find((row) => row.deviceName === deviceName)?.overrideMode
    }).toBe('ViewOnly')

    await signOut(page)
    await loginThroughUi(page, userName, password)
    await page.goto('/app/devices')
    await page.getByLabel('Search').fill(sourceId)

    const limitedApi = await request.newContext({ baseURL: API_BASE_URL })
    await expectStatus(await limitedApi.post('/api/auth/login', { data: { userName, password } }), 200, 'viewer can still authenticate')
    await waitFor('viewer cannot manage users', async () => {
      const response = await limitedApi.get('/api/admin/users')
      return response.status() === 403
    })

    await limitedApi.dispose()
    await virtual.dispose()
    await api.dispose()
  })
})
