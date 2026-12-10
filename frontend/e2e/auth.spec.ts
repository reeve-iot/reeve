import { expect, test } from '@playwright/test'
import { RUN_ID, SESSION_COOKIE_NAME } from './support/env'
import { createRole, createUser, json, newApiContext } from './support/api'
import { loginThroughUi, switchToAdvancedView } from './support/ui'
import { resetDatabase } from './support/seed'
import { skipWithoutAdminPassword } from './support/prerequisites'

test.describe('Authentication & RBAC', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run auth E2E tests.')

  test('@smoke: Admin login shows all sidebar sections', async ({ page, request: baseRequest }) => {
    const api = await newApiContext(baseRequest)
    await resetDatabase(api)

    await loginThroughUi(page)

    await switchToAdvancedView(page)

    await expect(page.getByRole('link', { name: 'Physical devices', exact: true })).toBeVisible()
    await expect(page.getByRole('link', { name: 'Automations', exact: true })).toBeVisible()
    await expect(page.getByRole('link', { name: 'Workflows', exact: true })).toBeVisible()
    await expect(page.getByRole('link', { name: 'Scenes', exact: true })).toBeVisible()
    await expect(page.getByRole('link', { name: 'Dashboard', exact: true })).toBeVisible()
    await expect(page.getByRole('link', { name: 'Household', exact: true })).toBeVisible()
    await page.goto('/app/admin/users')
    await expect(page).toHaveURL(/\/app\/admin\/users/)

    await api.dispose()
  })

  test('@smoke: Viewer role (alice) cannot access admin sections', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-auth`
    await resetDatabase(api)

    const viewerRole = await createRole(api, `Viewer ${suffix}`, ['devices.view', 'dashboards.view'])
    const alice = await createUser(api, `alice-${suffix}`, `Alice ${suffix}`, `alice-${suffix}!`, [viewerRole.id])

    await loginThroughUi(page, alice.userName, `alice-${suffix}!`)

    await expect(page.getByRole('link', { name: 'Physical devices', exact: true })).toHaveCount(0)
    await expect(page.getByRole('link', { name: 'Dashboard', exact: true })).toBeVisible()
    await expect(page.getByRole('link', { name: 'Users & roles' })).toHaveCount(0)
    await expect(page.getByRole('link', { name: 'Automations' })).toHaveCount(0)

    await page.goto('/app/devices', { waitUntil: 'domcontentloaded' })
    await expect(page.getByText('restricted')).toHaveCount(0)

    await page.goto('/app/admin/users', { waitUntil: 'domcontentloaded' })
    await expect(page.getByText('restricted')).toBeVisible()

    await api.dispose()
  })

  test('Automation Editor role (bob) can view automations but not manage users', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-auth`
    await resetDatabase(api)

    const automationRole = await createRole(api, `Automation Editor ${suffix}`, [
      'devices.view',
      'automations.manage',
    ])
    const bob = await createUser(api, `bob-${suffix}`, `Bob ${suffix}`, `bob-${suffix}!`, [automationRole.id])

    await loginThroughUi(page, bob.userName, `bob-${suffix}!`)

    await switchToAdvancedView(page)

    await expect(page.getByRole('link', { name: 'Automations' })).toBeVisible()
    await expect(page.getByRole('link', { name: 'Workflows' })).toBeVisible()
    await expect(page.getByRole('link', { name: 'Users & roles' })).toHaveCount(0)

    await page.goto('/app/admin/users', { waitUntil: 'domcontentloaded' })
    await expect(page.getByText('restricted')).toBeVisible()

    await api.dispose()
  })

  test('Session remains valid after server clock advances', async ({ page, request: baseRequest }) => {
    test.setTimeout(90_000)
    const api = await newApiContext(baseRequest)
    await resetDatabase(api)

    await loginThroughUi(page)

    const initialCookies = await page.context().cookies()
    const sessionCookie = initialCookies.find((c) => c.name === SESSION_COOKIE_NAME)
    expect(sessionCookie).toBeDefined()

    await api.post('/api/test/time/advance', { params: { seconds: 120 } })

    await page.goto('/app/dashboard')
    await page.waitForLoadState('networkidle')

    await expect(page.getByRole('link', { name: 'Dashboard', exact: true })).toBeVisible()

    await api.dispose()
  })

  test('Permission changes take effect on next login', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-auth`
    await resetDatabase(api)

    const minimalRole = await createRole(api, `Minimal ${suffix}`, [])
    const alicePassword = `Alice-${suffix}1!`
    const alice = await createUser(api, `alice2-${suffix}`, `Alice 2 ${suffix}`, alicePassword, [minimalRole.id])

    await loginThroughUi(page, alice.userName, alicePassword)
    const beforeGrant = await json<{ permissions: string[] }>(
      await page.request.get('/api/auth/me'),
      'read the session before the grant',
    )
    expect(
      beforeGrant.permissions,
      'this user was supposed to start with no permissions — the assertion after the grant would be vacuous',
    ).not.toContain('devices.view')

    await api.put(`/api/admin/roles/${minimalRole.id}`, {
      data: { name: `Minimal ${suffix}`, description: 'Updated', permissionCodes: ['devices.view'] },
    })

    await loginThroughUi(page, alice.userName, alicePassword)

    const afterGrant = await json<{ permissions: string[] }>(
      await page.request.get('/api/auth/me'),
      'read the session after the grant',
    )
    expect(
      afterGrant.permissions,
      'the freshly-granted devices.view did not take effect on the next login',
    ).toContain('devices.view')

    await api.dispose()
  })
})
