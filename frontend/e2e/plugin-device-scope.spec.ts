import { randomUUID } from 'node:crypto'
import { expect, test } from '@playwright/test'
import { RUN_ID } from './support/env'
import { newApiContext } from './support/api'
import { resetDatabase } from './support/seed'
import { loginThroughUi } from './support/ui'
import { seedPermissionedRepository } from './support/functional-fixtures'
import { skipWithoutAdminPassword } from './support/prerequisites'

test.describe('plugin device-type scope (consent screen)', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run plugin device-scope E2E tests.')

  async function openInstall(page: import('@playwright/test').Page, repositoryId: string) {
    await page.goto(`/app/admin/plugin-repositories/${repositoryId}`)
    await expect(page.getByRole('button', { name: /^Install$/ }).first()).toBeVisible({ timeout: 10_000 })
    await page.getByRole('button', { name: /^Install$/ }).first().click()
  }

  test('renders a deduped pre-checked row per requested device type and lets the operator narrow it', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}-scope`
    try {
      await resetDatabase(api)
      const seed = await seedPermissionedRepository(api, {
        slug: `p3/${suffix}`,
        displayName: `Scope Plugin ${suffix}`,
        pluginTypeId: `p3-scope-${suffix}`,
        permissions: ['devices.read'],
        deviceTypes: ['Climate', 'Lock', 'Lock'],
      })

      await loginThroughUi(page)
      await openInstall(page, seed.repositoryId)

      await expect(page.getByTestId('devtype-row-Lock')).toHaveCount(1)
      await expect(page.getByTestId('devtype-row-Climate').locator('input')).toBeChecked()
      await expect(page.getByTestId('devtype-row-Lock').locator('input')).toBeChecked()

      await page.getByTestId('devtype-row-Lock').locator('input').uncheck()
      await expect(page.getByTestId('devtype-row-Lock').locator('input')).not.toBeChecked()
      await expect(page.getByTestId('devtype-row-Climate').locator('input')).toBeChecked()
      await expect(page.getByTestId('install-submit')).toBeEnabled()
    } finally {
      await api.dispose()
    }
  })

  test('a plugin requesting no device types shows the "All device types" consent note', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}-alltypes`
    try {
      await resetDatabase(api)
      const seed = await seedPermissionedRepository(api, {
        slug: `p3/${suffix}`,
        displayName: `All Types Plugin ${suffix}`,
        pluginTypeId: `p3-alltypes-${suffix}`,
        permissions: ['devices.read'],
      })

      await loginThroughUi(page)
      await openInstall(page, seed.repositoryId)

      await expect(page.getByTestId('devtype-all')).toContainText(/all device types/i)
      await expect(page.getByTestId('devtype-row-Climate')).toHaveCount(0)
      await expect(page.getByTestId('install-submit')).toBeEnabled()
    } finally {
      await api.dispose()
    }
  })
})
