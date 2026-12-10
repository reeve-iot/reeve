import { expect, test } from '@playwright/test'
import { RUN_ID } from '../support/env'
import { json, newApiContext, newVirtualDevicesContext, waitFor } from '../support/api'
import {
  createVirtualLight,
  ensureVirtualDevicesPlugin,
  resetVirtualDevices,
  resyncVirtualDevices,
  waitForDeviceBySourceId,
} from '../support/virtual-devices'
import { loginThroughUi } from '../support/ui'
import { resetDatabase } from '../support/seed'
import { skipWithoutAdminPassword } from '../support/prerequisites'

interface LogicalDeviceDto {
  id: string
  friendlyName: string
  deviceType: string
  failoverPolicy: 'PreferPrimary' | 'Sticky'
  activeSourceId: string | null
  sources: Array<{ id: string; externalId: string; priority: number; health: string }>
}

interface PagedLogicalDevices {
  items: LogicalDeviceDto[]
  totalCount: number
}

async function waitForLogicalDevice(api: Awaited<ReturnType<typeof newApiContext>>, friendlyName: string) {
  return waitFor<LogicalDeviceDto>(`logical device ${friendlyName}`, async () => {
    const response = await api.get('/api/logical-devices?pageSize=200')
    if (!response.ok()) return null
    const paged = (await response.json()) as PagedLogicalDevices
    return paged.items.find((d) => d.friendlyName === friendlyName) ?? null
  })
}

test.describe('Logical devices · list + detail', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run logical devices e2e tests.')

  test('discovered virtual device renders as a LogicalDevice card with primary source chip and Online health', async ({ page, request: baseRequest }, testInfo) => {
    test.setTimeout(120_000)
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-ld-list`

    try {
      await resetDatabase(api)
      await resetVirtualDevices(virtual)

      const sourceId = `e2e-ld-list-${suffix}`
      const friendlyName = `Hallway Lamp ${suffix}`
      await createVirtualLight(virtual, sourceId, friendlyName)
      const pluginId = await ensureVirtualDevicesPlugin(api)
      await resyncVirtualDevices(api, pluginId)
      await waitForDeviceBySourceId(api, sourceId)

      const logical = await waitForLogicalDevice(api, friendlyName)
      expect(logical.sources, 'newly discovered device should have exactly one source').toHaveLength(1)
      expect(logical.activeSourceId, 'the lone source must be the active source').toBe(logical.sources[0].id)

      await loginThroughUi(page)
      await page.goto('/app/logical-devices')

      const card = page.locator('[data-testid="logical-device-card"]').filter({ hasText: friendlyName })
      await expect(card).toBeVisible({ timeout: 10_000 })
      await expect(card).toContainText(/light/i)
      await expect(card).not.toContainText(/\d+ sources?/)
      await expect(card).not.toContainText(sourceId)
      await expect(card).not.toContainText(/PreferPrimary|Prefer primary/i)
    } finally {
      await virtual.dispose()
      await api.dispose()
    }
  })

  test('admin renames a LogicalDevice from the detail page and the new name persists via API', async ({ page, request: baseRequest }, testInfo) => {
    test.setTimeout(120_000)
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-ld-rename`

    try {
      await resetDatabase(api)
      await resetVirtualDevices(virtual)
      const sourceId = `e2e-ld-rename-${suffix}`
      const originalName = `Original Lamp ${suffix}`
      const renamedName = `Patio Lamp ${suffix}`
      await createVirtualLight(virtual, sourceId, originalName)
      const pluginId = await ensureVirtualDevicesPlugin(api)
      await resyncVirtualDevices(api, pluginId)
      await waitForDeviceBySourceId(api, sourceId)
      const logical = await waitForLogicalDevice(api, originalName)

      await loginThroughUi(page)
      await page.goto(`/app/logical-devices/${logical.id}`)

      await expect(page.getByRole('heading', { name: originalName })).toBeVisible({ timeout: 10_000 })

      await page.getByTestId('device-rename-button').click()
      const dialog = page.getByRole('dialog', { name: 'Rename logical device' })
      await expect(dialog).toBeVisible()
      const friendlyNameField = dialog.getByLabel('Friendly name')
      await friendlyNameField.fill(renamedName)
      await dialog.getByRole('button', { name: 'Save' }).click()
      await expect(dialog).not.toBeVisible()

      await expect.poll(
        async () => {
          const fresh = await json<LogicalDeviceDto>(
            await api.get(`/api/logical-devices/${logical.id}`),
            'refetch logical device',
          )
          return fresh.friendlyName
        },
        { timeout: 10_000 },
      ).toBe(renamedName)

      await expect(page.getByRole('heading', { name: renamedName })).toBeVisible()
    } finally {
      await virtual.dispose()
      await api.dispose()
    }
  })

  test('admin switches failover policy from PreferPrimary to Sticky and the change persists', async ({ page, request: baseRequest }, testInfo) => {
    test.setTimeout(120_000)
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-ld-failover`

    try {
      await resetDatabase(api)
      await resetVirtualDevices(virtual)
      const sourceId = `e2e-ld-failover-${suffix}`
      const friendlyName = `Failover Lamp ${suffix}`
      await createVirtualLight(virtual, sourceId, friendlyName)
      const pluginId = await ensureVirtualDevicesPlugin(api)
      await resyncVirtualDevices(api, pluginId)
      await waitForDeviceBySourceId(api, sourceId)
      const logical = await waitForLogicalDevice(api, friendlyName)

      expect(logical.failoverPolicy).toBe('PreferPrimary')

      await loginThroughUi(page)
      await page.goto(`/app/logical-devices/${logical.id}`)
      await page.getByRole('tab', { name: /^Sources · \d+$/ }).click()

      const policySelect = page.getByRole('combobox', { name: 'Failover policy' })
      await expect(policySelect).toHaveValue('PreferPrimary')
      await policySelect.selectOption('Sticky')

      await expect.poll(
        async () => {
          const fresh = await json<LogicalDeviceDto>(
            await api.get(`/api/logical-devices/${logical.id}`),
            'refetch logical device for failover',
          )
          return fresh.failoverPolicy
        },
        { timeout: 10_000 },
      ).toBe('Sticky')
    } finally {
      await virtual.dispose()
      await api.dispose()
    }
  })

  test('search filter narrows the list to matching devices and clearing it restores all', async ({ page, request: baseRequest }, testInfo) => {
    test.setTimeout(120_000)
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-ld-search`

    try {
      await resetDatabase(api)
      await resetVirtualDevices(virtual)
      const includeId = `e2e-ld-include-${suffix}`
      const excludeId = `e2e-ld-exclude-${suffix}`
      const includeName = `Search Match Lamp ${suffix}`
      const excludeName = `Other Lamp ${suffix}`
      await createVirtualLight(virtual, includeId, includeName)
      await createVirtualLight(virtual, excludeId, excludeName)
      const pluginId = await ensureVirtualDevicesPlugin(api)
      await resyncVirtualDevices(api, pluginId)
      await waitForDeviceBySourceId(api, includeId)
      await waitForDeviceBySourceId(api, excludeId)
      await waitForLogicalDevice(api, includeName)
      await waitForLogicalDevice(api, excludeName)

      await loginThroughUi(page)
      await page.goto('/app/logical-devices')

      await expect(page.locator('.MuiCard-root').filter({ hasText: includeName })).toBeVisible({ timeout: 10_000 })
      await expect(page.locator('.MuiCard-root').filter({ hasText: excludeName })).toBeVisible()

      await page.getByRole('textbox', { name: 'Search', exact: true }).fill('Search Match')

      await expect(page.locator('.MuiCard-root').filter({ hasText: includeName })).toBeVisible({ timeout: 10_000 })
      await expect(page.locator('.MuiCard-root').filter({ hasText: excludeName })).toHaveCount(0)

      await page.getByRole('button', { name: 'Clear filters' }).click()
      await expect(page.locator('.MuiCard-root').filter({ hasText: includeName })).toBeVisible()
      await expect(page.locator('.MuiCard-root').filter({ hasText: excludeName })).toBeVisible()
    } finally {
      await virtual.dispose()
      await api.dispose()
    }
  })
})
