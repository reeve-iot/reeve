import { randomUUID } from 'node:crypto'
import { expect, test, type APIRequestContext } from '@playwright/test'
import { createRole, createUser, expectStatus, json, newApiContext, newVirtualDevicesContext } from './support/api'
import { RUN_ID } from './support/env'
import { loginThroughUi, START_GREETING } from './support/ui'
import {
  createVirtualLight,
  ensureVirtualDevicesPlugin,
  resetVirtualDevices,
  resyncVirtualDevices,
  waitForDeviceBySourceId,
} from './support/virtual-devices'
import { skipWithoutAdminPassword } from './support/prerequisites'

const FRESHNESS_TOKEN_PATTERN = /\b(fresh|stale|unknown)\b/i

const NON_START_ROUTE = '/app/e2e-history-probe-not-a-route'

async function createBasicResident(api: APIRequestContext, suffix: string) {
  const role = await createRole(api, `E2E Drawer Resident ${suffix}`, ['devices.view'])
  const userName = `e2e-drawer-resident-${suffix}`
  const password = `E2E-drawer-${suffix}!`
  await createUser(api, userName, `E2E Drawer Resident ${suffix}`, password, [role.id])
  return { userName, password }
}

test.describe('Basic device drawer — browser history', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run the Basic drawer E2E tests.')

  test('browser Back dismisses the drawer, single Back leaves Start', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}`
    const sourceId = `e2e-basic-drawer-light-${suffix}`
    const deviceName = `Drawer Light ${suffix}`
    const roomName = `Drawer Room ${suffix}`

    await resetVirtualDevices(virtual)
    await createVirtualLight(virtual, sourceId, deviceName)
    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const discovered = await waitForDeviceBySourceId(api, sourceId)

    const room = await json<{ id: string }>(
      await api.post('/api/rooms', { data: { name: roomName, sortOrder: 0, icon: null } }),
      `create room ${roomName}`,
    )
    await expectStatus(
      await api.put(`/api/devices/${discovered.id}/assignment`, { data: { roomId: room.id } }),
      200,
      `assign ${deviceName} to ${roomName}`,
    )

    const resident = await createBasicResident(api, suffix)
    await loginThroughUi(page, resident.userName, resident.password)

    await page.goto(NON_START_ROUTE, { waitUntil: 'domcontentloaded' })
    await expect(page.getByText(/page not found/i)).toBeVisible()
    await page.goto('/app', { waitUntil: 'domcontentloaded' })

    const start = page.locator('#main-content')
    await expect(start.getByRole('heading', { level: 1, name: START_GREETING })).toBeVisible()

    const roomSection = page.getByRole('region', { name: roomName })
    await expect(roomSection).toBeVisible()

    const stackBefore = await page.evaluate(() => ({
      length: window.history.length,
      idx: (window.history.state as { idx?: number } | null)?.idx ?? null,
    }))

    await roomSection.getByRole('button', { name: deviceName, exact: true }).click()

    const drawer = page.getByRole('dialog', { name: deviceName })
    await expect(drawer).toBeVisible()
    await expect(page).toHaveURL(/\/app$/)

    const stackOpen = await page.evaluate(() => ({
      length: window.history.length,
      idx: (window.history.state as { idx?: number } | null)?.idx ?? null,
    }))
    expect(
      stackOpen.idx,
      'opening the drawer pushed no history entry — Back cannot dismiss what was never pushed',
    ).toBe(stackBefore.idx === null ? null : stackBefore.idx + 1)

    for (const cardTitle of ['Control', 'History']) {
      await expect(drawer.getByRole('heading', { name: cardTitle, exact: true })).toBeVisible()
    }

    const spoken = await drawer.evaluate((root) => {
      const attributes = ['aria-label', 'title', 'alt']
      const values: string[] = [root.textContent ?? '']
      for (const element of root.querySelectorAll('*')) {
        for (const attribute of attributes) {
          const value = element.getAttribute(attribute)
          if (value !== null) values.push(value)
        }
      }
      return values.join('\n')
    })
    expect(spoken, 'the drawer speaks or shows the internal device id').not.toContain(discovered.id)
    expect(spoken, 'the drawer speaks or shows the device source id').not.toContain(sourceId)
    expect(spoken, 'the drawer speaks or shows an operator freshness token').not.toMatch(FRESHNESS_TOKEN_PATTERN)
    expect(spoken, 'the drawer speaks or shows a raw canonical metric key').not.toMatch(/\b\w+\.\w+\b(?![\w.]*\/)/)
    expect(spoken, 'the drawer speaks or shows a raw protocol/unit token').not.toMatch(
      /\b(linkquality|link_quality|lqi|rssi|snr|dBm|dBi)\b/i,
    )

    const analytics = await page.request.get('/api/analytics/properties')
    expect(analytics.ok(), `GET /api/analytics/properties -> ${analytics.status()}`).toBeTruthy()
    const metrics = ((await analytics.json()) as { deviceId: string }[]).filter(
      (metric) => metric.deviceId === discovered.id,
    )
    expect(
      metrics.length,
      'this device reports no numeric metric, so the History card rendered its no-data copy and the sweep above ' +
        'did NOT exercise the recharts series keys — the claim for the chart would be vacuous',
    ).toBeGreaterThan(0)

    await expect(drawer.getByRole('heading', { name: 'Recent activity', exact: true })).toHaveCount(0)

    await page.goBack()
    await expect(drawer).toBeHidden()
    await expect(page).toHaveURL(/\/app$/)
    await expect(start.getByRole('heading', { level: 1, name: START_GREETING })).toBeVisible()
    expect(
      await page.evaluate(() => (window.history.state as { idx?: number } | null)?.idx ?? null),
      'dismissing via Back did not return the router to the position it was opened from',
    ).toBe(stackBefore.idx)

    await page.goBack()
    await expect(page).toHaveURL(new RegExp(`${NON_START_ROUTE}$`))
    await expect(page.getByText(/page not found/i)).toBeVisible({ timeout: 30_000 })

    await virtual.dispose()
    await api.dispose()
  })

  test('closing with the explicit control also consumes the pushed entry', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}`
    const sourceId = `e2e-basic-drawer-dismiss-${suffix}`
    const deviceName = `Drawer Dismiss ${suffix}`

    await resetVirtualDevices(virtual)
    await createVirtualLight(virtual, sourceId, deviceName)
    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const discovered = await waitForDeviceBySourceId(api, sourceId)

    const resident = await createBasicResident(api, suffix)
    await loginThroughUi(page, resident.userName, resident.password)

    await page.goto(NON_START_ROUTE, { waitUntil: 'domcontentloaded' })
    await expect(page.getByText(/page not found/i)).toBeVisible()
    await page.goto('/app', { waitUntil: 'domcontentloaded' })
    await expect(page.locator('#main-content').getByRole('heading', { level: 1, name: START_GREETING })).toBeVisible()

    await page.getByRole('button', { name: deviceName, exact: true }).first().click()
    const drawer = page.getByRole('dialog', { name: deviceName })
    await expect(drawer).toBeVisible()

    await drawer.getByRole('button', { name: 'Close', exact: true }).click()
    await expect(drawer).toBeHidden()
    await expect(page).toHaveURL(/\/app$/)

    await page.goBack()
    await expect(page).toHaveURL(/\/app$/)
    await expect(page.locator('#main-content').getByRole('heading', { level: 1, name: START_GREETING })).toBeVisible()

    await page.goBack()
    await expect(page.getByText(/page not found/i)).toBeVisible()

    expect(discovered.id).toBeTruthy()

    await virtual.dispose()
    await api.dispose()
  })

  test('a double-clicked backdrop dismissal does not throw the resident off Start', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}`
    const sourceId = `e2e-basic-drawer-double-${suffix}`
    const deviceName = `Drawer Double ${suffix}`

    await resetVirtualDevices(virtual)
    await createVirtualLight(virtual, sourceId, deviceName)
    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const discovered = await waitForDeviceBySourceId(api, sourceId)

    const resident = await createBasicResident(api, suffix)
    await loginThroughUi(page, resident.userName, resident.password)

    await page.goto(NON_START_ROUTE, { waitUntil: 'domcontentloaded' })
    await expect(page.getByText(/page not found/i)).toBeVisible()
    await page.goto('/app', { waitUntil: 'domcontentloaded' })
    await expect(page.locator('#main-content').getByRole('heading', { level: 1, name: START_GREETING })).toBeVisible()

    await page.getByRole('button', { name: deviceName, exact: true }).first().click()
    const drawer = page.getByRole('dialog', { name: deviceName })
    await expect(drawer).toBeVisible()

    const drawerIdx = await page.evaluate(
      () => (window.history.state as { idx?: number } | null)?.idx ?? null,
    )

    const backdrop = page.locator('.MuiBackdrop-root').filter({ visible: true }).first()
    await expect(backdrop, 'the drawer rendered no backdrop to dismiss').toBeVisible()
    await backdrop.dblclick()

    await expect(drawer).toBeHidden()
    await expect(page).toHaveURL(/\/app$/)
    await expect(page.locator('#main-content').getByRole('heading', { level: 1, name: START_GREETING })).toBeVisible()
    expect(
      await page.evaluate(() => (window.history.state as { idx?: number } | null)?.idx ?? null),
      'a dismissal gesture moved the history position — it must only clear the current entry',
    ).toBe(drawerIdx)

    await page.goBack()
    await expect(page).toHaveURL(/\/app$/)
    await page.goBack()
    await expect(page).toHaveURL(new RegExp(`${NON_START_ROUTE}$`))
    await expect(page.getByText(/page not found/i)).toBeVisible({ timeout: 30_000 })

    expect(discovered.id).toBeTruthy()

    await virtual.dispose()
    await api.dispose()
  })

  test('focus lands on the surviving twin tile after un-favouriting from inside the drawer', async ({
    page,
    request: baseRequest,
  }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}`
    const sourceId = `e2e-basic-drawer-twin-${suffix}`
    const deviceName = `Drawer Twin ${suffix}`
    const roomName = `Drawer Twin Room ${suffix}`

    await resetVirtualDevices(virtual)
    await createVirtualLight(virtual, sourceId, deviceName)
    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const discovered = await waitForDeviceBySourceId(api, sourceId)

    const room = await json<{ id: string }>(
      await api.post('/api/rooms', { data: { name: roomName, sortOrder: 0, icon: null } }),
      `create room ${roomName}`,
    )
    await expectStatus(
      await api.put(`/api/devices/${discovered.id}/assignment`, { data: { roomId: room.id } }),
      200,
      `assign ${deviceName} to ${roomName}`,
    )

    const resident = await createBasicResident(api, suffix)
    await loginThroughUi(page, resident.userName, resident.password)
    await page.goto('/app', { waitUntil: 'domcontentloaded' })

    const roomSection = page.getByRole('region', { name: roomName })
    await expect(roomSection).toBeVisible()

    await roomSection.getByRole('button', { name: `Add to favourites: ${deviceName}`, exact: true }).click()

    const favouritesSection = page.getByRole('region', { name: 'Favourites' })
    await expect(favouritesSection).toBeVisible()

    const favouriteTile = favouritesSection.getByRole('button', { name: deviceName, exact: true })
    const roomTile = roomSection.getByRole('button', { name: deviceName, exact: true })
    await expect(favouriteTile).toBeVisible()
    await expect(roomTile).toBeVisible()

    await favouriteTile.click()
    const drawer = page.getByRole('dialog', { name: deviceName })
    await expect(drawer).toBeVisible()

    await drawer.getByRole('button', { name: `Remove from favourites: ${deviceName}`, exact: true }).click()
    await expect(favouriteTile).toBeHidden()

    await drawer.getByRole('button', { name: 'Close', exact: true }).click()
    await expect(drawer).toBeHidden()

    await expect(roomTile).toBeFocused()

    await virtual.dispose()
    await api.dispose()
  })
})
