import { expect, test } from '@playwright/test'
import { RUN_ID } from './support/env'
import { json, newApiContext, newVirtualDevicesContext } from './support/api'
import { createVirtualLight, ensureVirtualDevicesPlugin, resetVirtualDevices, resyncVirtualDevices, waitForDeviceBySourceId } from './support/virtual-devices'
import { loginThroughUi, gotoPhysicalDeviceInventory } from './support/ui'
import { resetDatabase } from './support/seed'
import { skipWithoutAdminPassword } from './support/prerequisites'

test.describe('Mobile Companion', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run mobile E2E tests.')

  test('PWA manifest and installable metadata', async ({ page, request: baseRequest }) => {
    const api = await newApiContext(baseRequest)

    try {
      await resetDatabase(api)
      await page.goto('/app/dashboard')

      const manifestHref = await page.locator('link[rel="manifest"]').getAttribute('href')
      expect(manifestHref).toBe('/manifest.webmanifest')

      const manifestResponse = await page.request.get(manifestHref!)
      await expect(manifestResponse, 'load PWA manifest').toBeOK()
      const manifest = await manifestResponse.json() as {
        name?: string
        short_name?: string
        id?: string
        start_url?: string
        display?: string
        icons?: Array<{ src?: string; sizes?: string; type?: string }>
      }
      expect(manifest).toMatchObject({
        name: 'Reeve',
        short_name: 'Reeve',
        id: '/app/dashboard',
        start_url: '/app',
        display: 'standalone',
      })
      expect(manifest.icons?.some((icon) => icon.src === '/favicon.svg' && icon.sizes === 'any')).toBe(true)
    } finally {
      await api.dispose()
    }
  })

  test('Mobile viewport responsiveness', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-mobile-responsive`

    try {
      await resetDatabase(api)
      await seedMobileLight(api, virtual, suffix)
      await page.setViewportSize({ width: 375, height: 667 })
      await loginThroughUi(page)

      await page.getByRole('button', { name: 'Open navigation menu' }).click()
      await gotoPhysicalDeviceInventory(page)

      await expect(page.getByRole('heading', { level: 1, name: 'Physical devices' })).toBeVisible()
      await expect(page.getByText(`Mobile Light ${suffix}`)).toBeInViewport()
      await expect(
        page.getByRole('link', { name: `Open Mobile Light ${suffix} detail` }),
      ).toBeInViewport()
    } finally {
      await virtual.dispose()
      await api.dispose()
    }
  })

  test.fixme('Quick toggle from mobile favorites', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-mobile-favorites`

    try {
      await resetDatabase(api)
      const device = await seedMobileLight(api, virtual, suffix)
      await page.setViewportSize({ width: 375, height: 667 })
      await loginThroughUi(page)

      await page.getByRole('button', { name: 'Open navigation menu' }).click()
      await gotoPhysicalDeviceInventory(page)

      const card = page.getByTestId('physical-device-card').filter({ hasText: `Mobile Light ${suffix}` })
      await expect(card).toBeVisible()
      await card.getByRole('button', { name: 'Add to favorites' }).click()

      await expect.poll(async () => {
        const preferences = await json<{ favoriteDeviceIds: string[] }>(
          await api.get('/api/users/me/preferences'),
          'get user preferences',
        )
        return preferences.favoriteDeviceIds
      }, { timeout: 5000 }).toContain(device.id)

      await card.getByRole('button', { name: 'Remove from favorites' }).click()
      await expect.poll(async () => {
        const preferences = await json<{ favoriteDeviceIds: string[] }>(
          await api.get('/api/users/me/preferences'),
          'get user preferences after unfavorite',
        )
        return preferences.favoriteDeviceIds
      }, { timeout: 5000 }).not.toContain(device.id)
    } finally {
      await virtual.dispose()
      await api.dispose()
    }
  })

  test('Mobile navigation drawer', async ({ page, request: baseRequest }) => {
    const api = await newApiContext(baseRequest)

    try {
      await resetDatabase(api)
      await page.setViewportSize({ width: 375, height: 667 })
      await loginThroughUi(page, undefined, undefined, { view: 'basic' })

      const navButton = page.getByRole('button', { name: 'Open navigation menu' })
      await expect(navButton).toBeVisible()

      await navButton.click()
      const nav = page.getByRole('navigation', { name: /primary navigation/i })
      await expect(nav.getByRole('link', { name: 'Dashboard', exact: true })).toBeVisible()
      await expect(nav.getByRole('link', { name: 'Physical devices', exact: true })).toHaveCount(0)
      await nav.getByRole('link', { name: 'Scenes', exact: true }).click()
      await expect(page.getByRole('heading', { level: 1, name: 'Scenes' })).toBeVisible()
    } finally {
      await api.dispose()
    }
  })
})

async function seedMobileLight(api: Awaited<ReturnType<typeof newApiContext>>, virtual: Awaited<ReturnType<typeof newVirtualDevicesContext>>, suffix: string) {
  await resetVirtualDevices(virtual)
  const sourceId = `e2e-mobile-light-${suffix}`
  await createVirtualLight(virtual, sourceId, `Mobile Light ${suffix}`)
  const pluginId = await ensureVirtualDevicesPlugin(api)
  await resyncVirtualDevices(api, pluginId)
  return waitForDeviceBySourceId(api, sourceId)
}
