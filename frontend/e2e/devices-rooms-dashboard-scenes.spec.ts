import { randomUUID } from 'node:crypto'
import { expect, test } from '@playwright/test'
import { RUN_ID } from './support/env'
import { createSharedDashboard, json, newApiContext, newVirtualDevicesContext } from './support/api'
import {
  createVirtualLight,
  ensureVirtualDevicesPlugin,
  patchVirtualState,
  resetVirtualDevices,
  resyncVirtualDevices,
  waitForDeviceBySourceId,
} from './support/virtual-devices'
import {
  chooseNativeOption,
  gotoLogicalDeviceDetail,
  gotoPhysicalDeviceInventory,
  loginThroughUi,
  switchToAdvancedView,
} from './support/ui'
import { skipWithoutAdminPassword } from './support/prerequisites'

test.describe.serial('UI devices, rooms, dashboards and scenes', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run UI E2E tests.')

  test('manages a virtual device through the UI and verifies friendly name in devices, dashboard and scenes', async ({ page, request }, testInfo) => {
    test.setTimeout(180_000)
    const api = await newApiContext(request)
    const virtual = await newVirtualDevicesContext(request)
    const suffix = `${RUN_ID}-r${testInfo.retry}-${randomUUID().slice(0, 8)}`
    const sourceId = `e2e-ui-light-${suffix}`
    const initialName = `E2E UI Virtual Light ${suffix}`
    const friendlyName = `E2E UI Friendly Light ${suffix}`
    const roomName = `E2E UI Lab ${suffix}`
    const renamedRoom = `E2E UI Lab Renamed ${suffix}`
    const sceneName = `E2E UI Evening ${suffix}`
    const sharedDashboardName = `E2E UI Shared ${suffix}`
    const personalDashboardName = `E2E UI Dashboard ${suffix}`

    await resetVirtualDevices(virtual)
    await createVirtualLight(virtual, sourceId, initialName)
    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const discovered = await waitForDeviceBySourceId(api, sourceId)
    await createSharedDashboard(api, sharedDashboardName, discovered.id, initialName)
    await json<{ id: string }>(
      await api.post('/api/dashboards/personal', {
        data: {
          name: personalDashboardName,
          definitionJson: JSON.stringify({
            version: 1,
            rootContainer: { id: randomUUID(), layout: 'leaf', sizes: [], children: [], widgets: [] },
          }),
        },
      }),
      `create personal dashboard ${personalDashboardName}`,
    )
    const createdRoom = await json<{ id: string; sortOrder: number }>(
      await api.post('/api/rooms', {
        data: { name: roomName, sortOrder: 900, icon: null },
      }),
      `create room ${roomName}`,
    )
    await json(
      await api.put(`/api/rooms/${createdRoom.id}`, {
        data: { name: renamedRoom, sortOrder: createdRoom.sortOrder, icon: null },
      }),
      `rename room ${roomName}`,
    )

    await loginThroughUi(page)
    await switchToAdvancedView(page)

    await gotoPhysicalDeviceInventory(page)
    await page.getByLabel('Search').fill(sourceId)
    const deviceCard = page.getByTestId('physical-device-card').filter({ hasText: initialName })
    await expect(deviceCard).toBeVisible()

    await gotoLogicalDeviceDetail(page, discovered.id)

    await page.getByTestId('device-rename-button').click()
    const renameDialog = page.getByRole('dialog', { name: 'Rename logical device' })
    await expect(renameDialog).toBeVisible()
    await renameDialog.getByLabel('Friendly name').fill(friendlyName)
    await renameDialog.getByRole('button', { name: 'Save', exact: true }).click()
    await expect(renameDialog).not.toBeVisible()
    await expect(page.getByRole('heading', { name: friendlyName })).toBeVisible()

    await page.getByRole('button', { name: 'More actions' }).click()
    await page.getByRole('menuitem', { name: 'Change room' }).click()
    const roomDialog = page.getByRole('dialog', { name: 'Assign room' })
    await expect(roomDialog).toBeVisible()
    await chooseNativeOption(roomDialog.getByRole('combobox'), renamedRoom)
    await roomDialog.getByRole('button', { name: 'Save', exact: true }).click()
    await expect(roomDialog).not.toBeVisible()
    await expect(page.getByText(renamedRoom, { exact: true }).first()).toBeVisible()

    await page.goto('/app/logical-devices', { waitUntil: 'domcontentloaded' })
    await expect(page.getByRole('heading', { level: 1, name: 'Logical devices' })).toBeVisible({ timeout: 30_000 })
    await page.getByLabel('Search').fill(friendlyName)
    await expect(page.getByText(friendlyName).first()).toBeVisible({ timeout: 15_000 })

    await gotoPhysicalDeviceInventory(page)
    await page.getByLabel('Search').fill(sourceId)
    const matchingCard = page.getByTestId('physical-device-card').filter({ hasText: initialName })
    await expect(matchingCard).toBeVisible()
    await expect(matchingCard).toContainText(renamedRoom)
    await expect(matchingCard).toContainText('Light')

    await page.getByRole('link', { name: 'Dashboard', exact: true }).click()
    await expect(page.getByText(personalDashboardName).first()).toBeVisible()
    await page.getByText(personalDashboardName).first().click()
    await page.getByRole('button', { name: 'Edit dashboard' }).click()

    for (const widgetName of ['Text', 'Clock', 'Stat card', 'Image', 'Link', 'Historical chart', 'Statistics table']) {
      await page.getByRole('button', { name: 'Add widget' }).click()
      await page.getByRole('dialog', { name: 'Add widget' }).getByText(widgetName, { exact: true }).click()
      await expect(page.getByTestId(`dashboard-widget-${widgetTestId(widgetName)}`).first()).toBeVisible()
    }

    await page.getByRole('button', { name: 'Save' }).click()
    await expect(page.getByText('Saved', { exact: true })).toBeVisible()

    await page.getByRole('button', { name: 'Browse shared dashboards' }).click()
    const sharedDialog = page.getByRole('dialog', { name: 'Browse shared dashboards' })
    await sharedDialog.getByRole('button', { name: `Pin ${sharedDashboardName}` }).click()
    await sharedDialog.getByRole('button', { name: 'Close' }).click()
    await expect(page.getByText(sharedDashboardName).first()).toBeVisible()

    await json<{ id: string }>(
      await api.post('/api/scenes', {
        data: {
          name: sceneName,
          description: 'Created through Playwright API setup',
          icon: null,
          color: null,
          isEnabled: true,
          actions: [{ deviceId: discovered.id, capabilityKey: 'light.isOn', targetValueJson: JSON.stringify({ key: 'light.isOn', kind: 0, boolValue: true }) }],
        },
      }),
      `create scene ${sceneName}`,
    )

    await page.goto('/app/scenes', { waitUntil: 'domcontentloaded' })
    await expect(page.getByText(sceneName)).toBeVisible()

    await patchVirtualState(virtual, sourceId, { state: 'ON', brightness: 80 })
    await expect.poll(async () => {
      const detail = await json<{ state: { state: string; brightness: number } }>(
        await api.get(`/api/devices/${discovered.id}`),
        'poll device state',
      )
      return detail.state
    }).toMatchObject({ state: 'ON', brightness: 80 })

    await virtual.dispose()
    await api.dispose()
  })
})

function widgetTestId(name: string) {
  return {
    Text: 'text',
    Clock: 'clock',
    'Stat card': 'statCard',
    Image: 'image',
    Link: 'link',
    'Historical chart': 'historicalChart',
    'Statistics table': 'statisticsTable',
  }[name]!
}
