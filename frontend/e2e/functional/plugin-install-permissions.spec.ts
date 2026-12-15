import { expect, test } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { newApiContext } from '../support/api'
import { loginThroughUi } from '../support/ui'
import { resetDatabase } from '../support/seed'
import { seedPermissionedRepository } from '../support/functional-fixtures'

test.describe('Plugin permission consent + install', () => {
  async function gotoRepoDetailAndOpenInstall(page: import('@playwright/test').Page, repositoryId: string) {
    await page.goto(`/app/admin/plugin-repositories/${repositoryId}`)
    await expect(page.getByRole('button', { name: /^Install$/ }).first()).toBeVisible({ timeout: 10_000 })
    await page.getByRole('button', { name: /^Install$/ }).first().click()
  }

  test('consent rows are pre-checked with risk chips; unchecking optional shows no warning', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-consent`
    try {
      await resetDatabase(api)
      const seed = await seedPermissionedRepository(api, {
        slug: `p5/${suffix}`,
        displayName: `Consent Plugin ${suffix}`,
        pluginTypeId: `p5-consent-${suffix}`,
        permissions: ['devices.control!', 'http.outbound'],
        deviceTypes: ['Climate', 'Lock'],
      })

      await loginThroughUi(page)
      await gotoRepoDetailAndOpenInstall(page, seed.repositoryId)

      const ctrlRow = page.getByTestId('perm-row-devices.control')
      await expect(ctrlRow).toBeVisible()
      await expect(ctrlRow.locator('input[type="checkbox"]')).toBeChecked()
      await expect(ctrlRow).toContainText(/high/i)
      await expect(page.getByTestId('perm-row-http.outbound').locator('input[type="checkbox"]')).toBeChecked()
      await expect(page.getByTestId('devtype-row-Climate').locator('input')).toBeChecked()
      await expect(page.getByTestId('devtype-row-Lock').locator('input')).toBeChecked()

      await page.getByTestId('perm-row-http.outbound').locator('input').uncheck()
      await expect(page.getByTestId('perm-row-http.outbound').locator('input[type="checkbox"]')).not.toBeChecked()
      await expect(page.getByTestId('perm-required-warning-http.outbound')).toHaveCount(0)

      await page.getByTestId('devtype-row-Lock').locator('input').uncheck()
      await expect(page.getByTestId('devtype-row-Lock').locator('input')).not.toBeChecked()
      await expect(page.getByTestId('devtype-row-Climate').locator('input')).toBeChecked()

      await expect(page.getByTestId('install-submit')).toBeEnabled()
    } finally {
      await api.dispose()
    }
  })

  test('a required permission cannot be withheld — the row is checked and locked, Install stays enabled', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-required`
    try {
      await resetDatabase(api)
      const seed = await seedPermissionedRepository(api, {
        slug: `p5/${suffix}`,
        displayName: `Required Permission Plugin ${suffix}`,
        pluginTypeId: `p5-required-${suffix}`,
        permissions: ['devices.control!'],
      })
      await loginThroughUi(page)
      await gotoRepoDetailAndOpenInstall(page, seed.repositoryId)

      const requiredBox = page.getByTestId('perm-row-devices.control').locator('input[type="checkbox"]')
      await expect(requiredBox).toBeChecked()
      await expect(requiredBox).toBeDisabled()

      await expect(page.getByTestId('perm-required-warning-devices.control')).toHaveCount(0)

      await expect(page.getByTestId('install-submit')).toBeEnabled()
    } finally {
      await api.dispose()
    }
  })

  test('a plugin requesting no permissions shows the no-special-permissions state, Install enabled', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-none`
    try {
      await resetDatabase(api)
      const seed = await seedPermissionedRepository(api, {
        slug: `p5/${suffix}`,
        displayName: `No Permissions Plugin ${suffix}`,
        pluginTypeId: `p5-none-${suffix}`,
      })
      await loginThroughUi(page)
      await gotoRepoDetailAndOpenInstall(page, seed.repositoryId)

      await expect(page.getByTestId('perm-none')).toBeVisible()
      await expect(page.getByText(/no special permissions requested/i)).toBeVisible()
      await expect(page.getByTestId('install-submit')).toBeEnabled()
    } finally {
      await api.dispose()
    }
  })

  test('a device plugin with no deviceTypes shows the "All device types" consent note', async ({ page, request }, testInfo) => {
    const api = await newApiContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-alltypes`
    try {
      await resetDatabase(api)
      const seed = await seedPermissionedRepository(api, {
        slug: `p5/${suffix}`,
        displayName: `All Types Consent Plugin ${suffix}`,
        pluginTypeId: `p5-alltypes-${suffix}`,
        permissions: ['devices.read'],
      })
      await loginThroughUi(page)
      await gotoRepoDetailAndOpenInstall(page, seed.repositoryId)

      await expect(page.getByTestId('perm-row-devices.read')).toBeVisible()
      await expect(page.getByTestId('devtype-all')).toContainText(/all device types/i)
      await expect(page.getByTestId('install-submit')).toBeEnabled()
    } finally {
      await api.dispose()
    }
  })
})
