import { expect, request as playwrightRequest, test } from '@playwright/test'
import { API_BASE_URL, RUN_ID } from './support/env'
import { createRole, createUser, getDevice, getDevices, login, newApiContext, newVirtualDevicesContext } from './support/api'
import { createVirtualLight, ensureVirtualDevicesPlugin, resetVirtualDevices, resyncVirtualDevices, waitForDeviceBySourceId } from './support/virtual-devices'
import { loginThroughUi, gotoLogicalDeviceDetail, gotoPhysicalDeviceInventory } from './support/ui'
import { resetDatabase } from './support/seed'
import { skipWithoutAdminPassword } from './support/prerequisites'

test.describe('Device Management', () => {
  skipWithoutAdminPassword('Set E2E_ADMIN_PASSWORD to run device E2E tests.')

  test('@smoke: List devices and filter by room', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-devices`
    await resetDatabase(api)

    await resetVirtualDevices(virtual)
    const light1 = await createVirtualLight(virtual, `e2e-light-1-${suffix}`, `Light 1 ${suffix}`)
    const light2 = await createVirtualLight(virtual, `e2e-light-2-${suffix}`, `Light 2 ${suffix}`)
    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const device1 = await waitForDeviceBySourceId(api, `e2e-light-1-${suffix}`)
    await waitForDeviceBySourceId(api, `e2e-light-2-${suffix}`)

    const room = await api.post('/api/rooms', {
      data: { name: `Test Room ${suffix}`, sortOrder: 0, icon: null },
    })
    const roomId = (await room.json()).id as string

    const assignResponse = await api.put(`/api/devices/${device1.id}/assignment`, {
      data: { roomId },
    })
    if (!assignResponse.ok()) {
      const error = await assignResponse.text()
      throw new Error(`Device assignment failed: ${assignResponse.status()} - ${error}`)
    }

    await loginThroughUi(page)
    await gotoPhysicalDeviceInventory(page)

    await expect(page.getByText(light1.friendlyName).first()).toBeVisible()
    await expect(page.getByText(light2.friendlyName).first()).toBeVisible()

    await page.getByRole('combobox', { name: 'Room' }).selectOption(roomId)
    await expect(page.getByText(light1.friendlyName).first()).toBeVisible({ timeout: 5000 })
    await expect(page.getByText(light2.friendlyName)).toHaveCount(0)

    await virtual.dispose()
    await api.dispose()
  })

  test('@smoke: Search devices by name and sourceId', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-devices`
    await resetDatabase(api)

    await resetVirtualDevices(virtual)
    const sourceId = `e2e-search-light-${suffix}`
    const friendlyName = `Unique Search Light ${suffix}`
    await createVirtualLight(virtual, sourceId, friendlyName)
    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    await waitForDeviceBySourceId(api, sourceId)

    await loginThroughUi(page)
    await gotoPhysicalDeviceInventory(page)

    const searchInput = page.getByPlaceholder('Search by device, room, or external id').first()
    await searchInput.fill(friendlyName)
    await expect(page.getByText(friendlyName).first()).toBeVisible()

    await searchInput.clear()
    await searchInput.fill(sourceId)
    await expect(page.getByText(friendlyName).first()).toBeVisible()

    await virtual.dispose()
    await api.dispose()
  })

  test('@smoke: Toggle light and verify UI updates @replicas', async ({ page, request: baseRequest }, testInfo) => {
    test.setTimeout(240_000)
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-devices`
    await resetDatabase(api, { awaitFreshSession: true })

    await resetVirtualDevices(virtual)
    const sourceId = `e2e-toggle-light-${suffix}`
    const friendlyName = `Toggle Light ${suffix}`
    await createVirtualLight(virtual, sourceId, friendlyName)
    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const device = await waitForDeviceBySourceId(api, sourceId)

    await loginThroughUi(page)
    await gotoPhysicalDeviceInventory(page)
    const deviceCard = page.getByTestId('physical-device-card').filter({ hasText: friendlyName })
    await expect(deviceCard).toBeVisible()

    const lightControl = deviceCard.locator('[data-testid="light-control-compact"]').first()
    await expect(lightControl).toBeVisible()
    const toggleCircle = lightControl.locator('> div').first()
    await toggleCircle.click()

    await expect.poll(async () => {
      const updatedDevice = await getDevice(api, device.id)
      return updatedDevice.state.on
    }, { timeout: 90_000 }).toBe(true)

    await expect(lightControl).toHaveAttribute('data-state-on', 'true', { timeout: 90_000 })

    await toggleCircle.click()

    await expect.poll(async () => {
      const updatedDevice = await getDevice(api, device.id)
      return updatedDevice.state.on
    }, { timeout: 90_000 }).toBe(false)

    await virtual.dispose()
    await api.dispose()
  })

  test('Edit device friendly name and persist after reload', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-devices`
    await resetDatabase(api)

    await resetVirtualDevices(virtual)
    const sourceId = `e2e-edit-light-${suffix}`
    const originalName = `Edit Light ${suffix}`
    await createVirtualLight(virtual, sourceId, originalName)
    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const device = await waitForDeviceBySourceId(api, sourceId)

    await loginThroughUi(page)
    await gotoLogicalDeviceDetail(page, device.id)

    const newName = `Renamed Light ${suffix}`
    await page.getByTestId('device-rename-button').click()
    const renameDialog = page.getByRole('dialog', { name: 'Rename logical device' })
    await expect(renameDialog).toBeVisible()
    await renameDialog.getByLabel('Friendly name').fill(newName)
    await renameDialog.getByRole('button', { name: 'Save', exact: true }).click()
    await expect(renameDialog).not.toBeVisible()
    await expect(page.getByRole('heading', { name: newName })).toBeVisible()

    await page.reload()
    await expect(page.getByRole('heading', { name: newName })).toBeVisible()

    const devices = await getDevices(api)
    const updated = devices.find((d) => d.id === device.id)
    expect(updated?.friendlyName).toBe(newName)

    await virtual.dispose()
    await api.dispose()
  })

  test('RBAC: Viewer cannot toggle device state', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-devices`
    await resetDatabase(api)

    const viewerRole = await createRole(api, `Viewer ${suffix}`, ['devices.view', 'rooms.view'])
    const alice = await createUser(api, `alice-${suffix}`, `Alice ${suffix}`, `alice-${suffix}!`, [viewerRole.id])

    await resetVirtualDevices(virtual)
    const sourceId = `e2e-rbac-light-${suffix}`
    const friendlyName = `RBAC Light ${suffix}`
    await createVirtualLight(virtual, sourceId, friendlyName)
    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const device = await waitForDeviceBySourceId(api, sourceId)

    await loginThroughUi(page, alice.userName, `alice-${suffix}!`)
    await gotoPhysicalDeviceInventory(page)
    const deviceCard = page.getByTestId('physical-device-card').filter({ hasText: friendlyName })
    await expect(deviceCard).toBeVisible()

    const lightControl = deviceCard.locator('[data-testid="light-control-compact"]').first()
    const toggleButton = lightControl.locator('> div').first()
    await toggleButton.click()

    const userApi = await playwrightRequest.newContext({
      baseURL: API_BASE_URL,
      ignoreHTTPSErrors: true,
      extraHTTPHeaders: { 'content-type': 'application/json' },
    })
    try {
      await login(userApi, alice.userName, `alice-${suffix}!`)
      const result = await userApi.post(`/api/devices/${device.id}/canonical-commands`, {
        data: {
          deviceType: 'Light',
          values: [{ key: 'light.isOn', kind: 'Toggle', boolValue: true }],
        },
      })
      expect(result.status()).toBe(403)
    } finally {
      await userApi.dispose()
    }

    const deviceBefore = await getDevice(api, device.id)
    expect(deviceBefore.state.on).toBe(false)

    await virtual.dispose()
    await api.dispose()
  })

  test('Assign device to room', async ({ page, request: baseRequest }, testInfo) => {
    const api = await newApiContext(baseRequest)
    const virtual = await newVirtualDevicesContext(baseRequest)
    const suffix = `${RUN_ID}-r${testInfo.retry}-devices`
    await resetDatabase(api)

    await resetVirtualDevices(virtual)
    const sourceId = `e2e-room-light-${suffix}`
    const friendlyName = `Room Light ${suffix}`
    await createVirtualLight(virtual, sourceId, friendlyName)
    const pluginId = await ensureVirtualDevicesPlugin(api)
    await resyncVirtualDevices(api, pluginId)
    const device = await waitForDeviceBySourceId(api, sourceId)

    const roomName = `Test Room ${suffix}`
    const roomRes = await api.post('/api/rooms', {
      data: { name: roomName, sortOrder: 0, icon: null },
    })
    const roomId = (await roomRes.json()).id as string

    await loginThroughUi(page)
    await gotoLogicalDeviceDetail(page, device.id)

    await page.getByRole('button', { name: 'More actions' }).click()
    await page.getByRole('menuitem', { name: 'Change room' }).click()
    const roomDialog = page.getByRole('dialog', { name: 'Assign room' })
    await expect(roomDialog).toBeVisible()
    const roomCombo = roomDialog.getByRole('combobox')
    await expect(roomCombo.locator(`option[value="${roomId}"]`)).toBeAttached()
    await roomCombo.selectOption(roomId)
    await expect(roomCombo).toHaveValue(roomId)

    const assignmentPutPromise = page.waitForResponse(
      (r) =>
        /\/api\/logical-devices\/[\w-]+\/room$/.test(r.url()) &&
        r.request().method() === 'PUT' &&
        r.ok(),
      { timeout: 15_000 },
    )
    await roomDialog.getByRole('button', { name: 'Save', exact: true }).click()
    await assignmentPutPromise

    const updated = await getDevice(api, device.id)
    expect(updated).toMatchObject({ roomId })

    await page.reload()
    await expect(page.getByText(roomName, { exact: true })).toBeVisible({ timeout: 15_000 })
    await page.getByRole('button', { name: 'More actions' }).click()
    await page.getByRole('menuitem', { name: 'Change room' }).click()
    const roomComboAfterReload = page.getByRole('dialog', { name: 'Assign room' }).getByRole('combobox')
    await expect(roomComboAfterReload.locator(`option[value="${roomId}"]`)).toBeAttached({ timeout: 15_000 })
    await expect(roomComboAfterReload).toHaveValue(roomId, { timeout: 15_000 })

    await virtual.dispose()
    await api.dispose()
  })
})
