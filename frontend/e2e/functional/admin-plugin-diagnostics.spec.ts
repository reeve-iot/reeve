import { expect, test } from '@playwright/test'
import { ADMIN_PASSWORD, RUN_ID } from '../support/env'
import { newApiContext, newVirtualDevicesContext } from '../support/api'
import { ensureVirtualDevicesPlugin } from '../support/virtual-devices'
import { loginThroughUi } from '../support/ui'
import { resetDatabase } from '../support/seed'

test.describe('Admin · Plugin Diagnostics', () => {
  test.skip(!ADMIN_PASSWORD, 'Set E2E_ADMIN_PASSWORD to run plugin diagnostics e2e tests.')

  test.beforeEach(async ({ request }) => {
    const api = await newApiContext(request)
    try {
      await resetDatabase(api)
    } finally {
      await api.dispose()
    }
  })

  test('diagnostics page renders header + plugin display name + type id for an existing instance', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-diag`

    try {
      const instanceId = await ensureVirtualDevicesPlugin(api)

      await loginThroughUi(page)
      await page.goto(`/app/admin/plugins/${instanceId}/diagnostics`)

      await expect(page.getByRole('heading', { name: 'Plugin diagnostics' })).toBeVisible({
        timeout: 10_000,
      })

      await expect(page.getByText('E2E Virtual Devices')).toBeVisible()
      await expect(page.getByText('virtual-devices').first()).toBeVisible()
      await expect(page.getByText('Plugin', { exact: true })).toBeVisible()
      await expect(page.getByText('Type', { exact: true })).toBeVisible()
      await expect(page.getByText('Health', { exact: true })).toBeVisible()

      void suffix
    } finally {
      await virtual.dispose()
      await api.dispose()
    }
  })
})
